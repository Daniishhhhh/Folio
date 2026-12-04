using System.Collections.Generic;
using System.Linq;
using Folio.Core;
using Xunit;

namespace Folio.UnitTests;

public sealed class ThumbnailGridFilterTests
{
    private sealed record TestMediaCard(MediaCategory? PhotoCategory, bool IsReviewRequired) : IFilterableMediaItem;

    private static List<TestMediaCard> CreateSampleCards() =>
    [
        new(MediaCategory.Screenshots, IsReviewRequired: false),
        new(MediaCategory.NightAndMood, IsReviewRequired: false),
        new(MediaCategory.GoldenHour, IsReviewRequired: false),
        new(MediaCategory.SkyAndSea, IsReviewRequired: false),
        new(MediaCategory.PortraitShots, IsReviewRequired: false),
        new(MediaCategory.EverydayPhotos, IsReviewRequired: false),
        new(MediaCategory.ReviewRequired, IsReviewRequired: true),
        new(MediaCategory.GoldenHour, IsReviewRequired: true),
    ];

    [Theory]
    [InlineData(MediaCategory.Screenshots, 1)]
    [InlineData(MediaCategory.NightAndMood, 1)]
    [InlineData(MediaCategory.GoldenHour, 1)]
    [InlineData(MediaCategory.SkyAndSea, 1)]
    [InlineData(MediaCategory.PortraitShots, 1)]
    [InlineData(MediaCategory.EverydayPhotos, 1)]
    [InlineData(MediaCategory.ReviewRequired, 2)]
    public void Apply_ReturnsExpectedSubsetForEachPhotoCategory(MediaCategory category, int expectedCount)
    {
        List<TestMediaCard> all = CreateSampleCards();

        List<TestMediaCard> filtered = MediaGridFilterLogic.Apply(all, category).ToList();

        Assert.Equal(expectedCount, filtered.Count);
        if (category == MediaCategory.ReviewRequired)
        {
            Assert.All(filtered, c => Assert.True(c.IsReviewRequired || c.PhotoCategory == MediaCategory.ReviewRequired));
        }
        else
        {
            Assert.All(filtered, c =>
            {
                Assert.False(c.IsReviewRequired);
                Assert.Equal(category, c.PhotoCategory);
            });
        }
    }

    [Fact]
    public void Apply_WithNullFilter_ReturnsAllItems()
    {
        List<TestMediaCard> all = CreateSampleCards();

        List<TestMediaCard> filtered = MediaGridFilterLogic.Apply(all, activeCategoryFilter: null).ToList();

        Assert.Equal(all.Count, filtered.Count);
    }

    [Fact]
    public void ApplySingleSelection_SelectingSecondCategoryDeselectsFirst()
    {
        List<CategoryCardLogic> cards = CategoryDisplayInfo.OrderedPhotoCategories
            .Select(d => new CategoryCardLogic(d.Category))
            .ToList();

        MediaGridFilterLogic.ApplySingleSelection(cards, MediaCategory.Screenshots);
        Assert.True(cards.Single(c => c.Category == MediaCategory.Screenshots).IsSelected);
        Assert.Equal(1, cards.Count(c => c.IsSelected));

        MediaGridFilterLogic.ApplySingleSelection(cards, MediaCategory.GoldenHour);
        Assert.False(cards.Single(c => c.Category == MediaCategory.Screenshots).IsSelected);
        Assert.True(cards.Single(c => c.Category == MediaCategory.GoldenHour).IsSelected);
        Assert.Equal(1, cards.Count(c => c.IsSelected));

        MediaGridFilterLogic.ApplySingleSelection(cards, null);
        Assert.Equal(0, cards.Count(c => c.IsSelected));
    }
}
