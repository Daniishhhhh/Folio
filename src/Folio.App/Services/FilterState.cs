using CommunityToolkit.Mvvm.ComponentModel;
using Folio.Core;

namespace Folio.App.Services;

/// <summary>
/// Observable UI filter state driving purely in-memory photo grid filtering (Task 4.1).
/// </summary>
public sealed partial class FilterState : ObservableObject
{
    // VideoCategory grid filter reserved for v2 when video thumbnails are added to ThumbnailItems.

    [ObservableProperty]
    public partial MediaCategory? ActiveCategoryFilter { get; set; }
}
