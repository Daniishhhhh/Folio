using System;
using System.Collections.Generic;
using Folio.App.ViewModels;
using Folio.Core;

namespace Folio.App.Services;

/// <summary>
/// Purely in-memory filter service selecting photo cards matching
/// the active category filter without querying SQLite (Task 4.1).
/// </summary>
public static class ThumbnailGridFilterService
{
    public static IEnumerable<ThumbnailCardViewModel> Apply(
        IEnumerable<ThumbnailCardViewModel> allItems,
        FilterState filter)
    {
        ArgumentNullException.ThrowIfNull(allItems);
        ArgumentNullException.ThrowIfNull(filter);

        return MediaGridFilterLogic.Apply(allItems, filter.ActiveCategoryFilter);
    }
}
