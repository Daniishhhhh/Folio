using System;
using System.Collections.Generic;
using System.Globalization;

namespace Folio.Core;

public interface IFilterableMediaItem
{
    MediaCategory? PhotoCategory { get; }

    bool IsReviewRequired { get; }
}

/// <summary>
/// Pure in-memory photo grid filtering and single-card selection helpers
/// shared between WinUI presentation models and unit tests (Task 4.1).
/// </summary>
public static class MediaGridFilterLogic
{
    public static IEnumerable<T> Apply<T>(
        IEnumerable<T> allItems,
        MediaCategory? activeCategoryFilter)
        where T : IFilterableMediaItem
    {
        ArgumentNullException.ThrowIfNull(allItems);

        if (activeCategoryFilter is null)
        {
            foreach (T item in allItems)
            {
                yield return item;
            }

            yield break;
        }

        foreach (T item in allItems)
        {
            if (MatchesPhotoFilter(item, activeCategoryFilter.Value))
            {
                yield return item;
            }
        }
    }

    public static bool MatchesPhotoFilter<T>(T item, MediaCategory activeCategoryFilter)
        where T : IFilterableMediaItem
    {
        if (activeCategoryFilter == MediaCategory.ReviewRequired)
        {
            return item.IsReviewRequired || item.PhotoCategory == MediaCategory.ReviewRequired;
        }

        return !item.IsReviewRequired && item.PhotoCategory == activeCategoryFilter;
    }

    public static void ApplySingleSelection(
        IEnumerable<CategoryCardLogic> cards,
        MediaCategory? activeCategory)
    {
        ArgumentNullException.ThrowIfNull(cards);

        foreach (CategoryCardLogic card in cards)
        {
            card.IsSelected = activeCategory.HasValue && card.Category == activeCategory.Value;
        }
    }

    public static string FormatActiveFilterLabel(MediaCategory? activeCategoryFilter) =>
        activeCategoryFilter.HasValue
            ? CategoryDisplayInfo.GetDescriptor(activeCategoryFilter.Value).DisplayName
            : "All Photos & Videos";

    public static string FormatFilterStatusSummary(int filteredCount, int totalCount, string activeFilterLabel) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Showing {Math.Max(0, filteredCount):N0} of {Math.Max(0, totalCount):N0} files in {activeFilterLabel}");
}
