using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Folio.App.ViewModels;
using Folio.Core;
using Microsoft.UI.Xaml.Media;

namespace Folio.App.Services;

public sealed record FlightCompletionItem(
    Guid ScannedFileId,
    MediaCategory Category,
    ImageSource? Thumbnail);

/// <summary>
/// Decoupled UI dialog and compositor flight animation host contract implemented
/// by <see cref="MainWindow"/> so ViewModels stay cleanly separated from XAML windows.
/// </summary>
public interface IOrganisationDialogHost
{
    Task<string?> PickDestinationFolderAsync();

    Task<OrganisationMode?> ChooseOrganisationModeAsync();

    Task<bool> ShowPreFlightReviewAsync(PreFlightReviewViewModel viewModel);

    Task<bool> ConfirmUndoAsync(OrganisationBatch batch);

    Task ShowAboutAsync();

    void DispatchFlightAnimations(
        IReadOnlyList<FlightCompletionItem> items,
        Action<Guid, MediaCategory> onItemFlightCompleted);
}
