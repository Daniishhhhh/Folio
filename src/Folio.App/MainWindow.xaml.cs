using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Folio.App.Controls;
using Folio.App.Services;
using Folio.App.ViewModels;
using Folio.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace Folio.App;

/// <summary>
/// Main application window enforcing minimum 1024x680 size, custom title bar, Alt+S shortcut,
/// and decoupling WinUI dialogs / Compositor flight overlay from ViewModels (Task 4.5–4.7).
/// Zero business logic resides in code-behind.
/// </summary>
public sealed partial class MainWindow : Window, IOrganisationDialogHost
{
    public MainViewModel ViewModel { get; }

    public MainWindow(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;

        InitializeComponent();
        ViewModel.SetDialogHost(this);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.Title = "FOLIO";

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 1024;
            presenter.PreferredMinimumHeight = 680;
        }

        AppWindow.Resize(new SizeInt32(1280, 800));
    }

    public async Task<string?> PickDestinationFolderAsync()
    {
        FolderPicker picker = new()
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        StorageFolder? selected = await picker.PickSingleFolderAsync();
        return selected?.Path;
    }

    public async Task<OrganisationMode?> ChooseOrganisationModeAsync()
    {
        if (Content?.XamlRoot is not XamlRoot xamlRoot)
        {
            return null;
        }

        var dialog = new ContentDialog
        {
            Title = "Choose Organisation Mode",
            Content = "Copy keeps your original files untouched. Move relocates originals after verifying SHA-256 checksums.",
            PrimaryButtonText = "Copy files",
            SecondaryButtonText = "Move files",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
        };

        ContentDialogResult result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => OrganisationMode.Copy,
            ContentDialogResult.Secondary => OrganisationMode.Move,
            _ => null,
        };
    }

    public async Task<bool> ShowPreFlightReviewAsync(PreFlightReviewViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Content?.XamlRoot is not XamlRoot xamlRoot)
        {
            return false;
        }

        var dialog = new PreFlightReviewDialog(viewModel)
        {
            XamlRoot = xamlRoot,
        };

        await dialog.ShowAsync();
        return viewModel.Approved;
    }

    public async Task<bool> ConfirmUndoAsync(OrganisationBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (Content?.XamlRoot is not XamlRoot xamlRoot)
        {
            return false;
        }

        bool isCopy = batch.Mode == OrganisationMode.Copy;
        string title = isCopy ? "Remove FOLIO Copies?" : "Undo Move Batch?";
        string body = isCopy
            ? $"Remove {batch.CompletedFileCount:N0} files that FOLIO copied to {batch.DestinationRootCanonicalPath}? Your originals were not affected."
            : $"Restore {batch.CompletedFileCount:N0} moved files back to their original locations? Files modified since moving will be skipped.";

        var dialog = new ContentDialog
        {
            Title = title,
            Content = body,
            PrimaryButtonText = isCopy ? "Remove Copies" : "Restore Files",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot,
        };

        ContentDialogResult result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary;
    }

    public async Task ShowAboutAsync()
    {
        if (Content?.XamlRoot is not XamlRoot xamlRoot)
        {
            return;
        }

        var dialog = new AboutDialog
        {
            XamlRoot = xamlRoot,
        };
        await dialog.ShowAsync();
    }

    public void DispatchFlightAnimations(
        IReadOnlyList<FlightCompletionItem> items,
        Action<Guid, MediaCategory> onItemFlightCompleted)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(onItemFlightCompleted);

        var requests = new List<FlightVisualRequest>(items.Count);
        foreach (FlightCompletionItem item in items)
        {
            UIElement? sourceEl = MainSplitContent.TryGetThumbnailElement(item.ScannedFileId);
            UIElement? targetEl = MainSplitContent.TryGetCategoryElement(item.Category);
            requests.Add(new FlightVisualRequest(
                item.ScannedFileId,
                sourceEl,
                targetEl,
                item.Thumbnail,
                () => onItemFlightCompleted(item.ScannedFileId, item.Category)));
        }

        FlightOverlay.DispatchFlights(requests);
    }

    private void RootLayoutGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.S)
        {
            return;
        }

        CoreVirtualKeyStates altState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu);
        if (!altState.HasFlag(CoreVirtualKeyStates.Down))
        {
            return;
        }

        // Never intercept Alt+S while focus is inside a TextBox (Rules.md)
        if (Content?.XamlRoot is not null && FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox)
        {
            return;
        }

        if (ViewModel.TryTriggerScanShortcut())
        {
            e.Handled = true;
        }
    }
}
