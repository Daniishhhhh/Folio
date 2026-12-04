using System.Linq;
using Folio.Core;
using Xunit;

namespace Folio.UnitTests;

public sealed class CategoryCardViewModelTests
{
    [Fact]
    public void OrderedPhotoCategories_ContainExpectedSevenCategoriesInDisplayOrder()
    {
        MediaCategory[] expected =
        [
            MediaCategory.Screenshots,
            MediaCategory.NightAndMood,
            MediaCategory.GoldenHour,
            MediaCategory.SkyAndSea,
            MediaCategory.PortraitShots,
            MediaCategory.EverydayPhotos,
            MediaCategory.ReviewRequired,
        ];

        MediaCategory[] actual = CategoryDisplayInfo.OrderedPhotoCategories.Select(d => d.Category).ToArray();
        Assert.Equal(expected, actual);

        CategoryDisplayInfo.CategoryDescriptor nightAndMood = CategoryDisplayInfo.GetDescriptor(MediaCategory.NightAndMood);
        Assert.Equal("Night & Moody", nightAndMood.DisplayName);
        Assert.False(nightAndMood.IsReviewRequired);
    }

    [Fact]
    public void CategoryCardLogic_GoldenHourWithFivePhotosAndConfidence72_FormatsBadgeWidthAndLabel()
    {
        var card = new CategoryCardLogic(MediaCategory.GoldenHour, initialCount: 5, averageConfidence: 0.72f);

        Assert.Equal("Golden Hour", card.CategoryName);
        Assert.Equal(5, card.PhotoCount);
        Assert.Equal("5", card.CountBadgeText);
        Assert.True(card.ShowConfidenceBar);
        Assert.True(card.ConfidenceBarWidth > 0.0);
        Assert.Equal(132.5, card.ConfidenceBarWidth);
        Assert.Equal("72% avg confidence", card.ConfidenceLabel);
        Assert.Equal("Golden Hour — 5 photos", card.AccessibilityName);
    }

    [Fact]
    public void CategoryCardLogic_ReviewRequired_HidesConfidenceBarAndZerosConfidence()
    {
        var card = new CategoryCardLogic(MediaCategory.ReviewRequired, initialCount: 4, averageConfidence: 0.14f);

        Assert.True(card.IsReviewRequired);
        Assert.Equal("Review Required", card.CategoryName);
        Assert.Equal("4", card.CountBadgeText);
        Assert.Equal(0.0f, card.AverageConfidence);
        Assert.False(card.ShowConfidenceBar);
        Assert.Equal(0.0, card.ConfidenceBarWidth);
        Assert.Equal(string.Empty, card.ConfidenceLabel);
        Assert.Equal("Review Required — 4 photos", card.AccessibilityName);
    }

    [Fact]
    public void FormatBytes_HandlesBytesKilobytesMegabytesAndGigabytes()
    {
        Assert.Equal("512 B", CategoryDisplayInfo.FormatBytes(512));
        Assert.Equal("1.5 KB", CategoryDisplayInfo.FormatBytes(1536));
        Assert.Equal("2.5 MB", CategoryDisplayInfo.FormatBytes(2_621_440));
        Assert.Equal("1.50 GB", CategoryDisplayInfo.FormatBytes(1_610_612_736));
    }
}
