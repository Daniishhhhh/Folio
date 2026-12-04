using System;
using System.Collections.Generic;
using System.Globalization;

namespace Folio.Core;

/// <summary>
/// Authoritative display ordering, metadata, and confidence-bar calculations
/// shared cleanly across presentation ViewModels and pure unit tests (Design.md §3, §5.2).
/// </summary>
public static class CategoryDisplayInfo
{
    public const double DefaultConfidenceTrackWidthPixels = 184.0;

    public sealed record CategoryDescriptor(
        MediaCategory Category,
        string DisplayName,
        string UnicodeIcon,
        bool IsReviewRequired);

    private static readonly CategoryDescriptor[] PhotoCategories =
    [
        new(MediaCategory.Screenshots, "Screenshots", "⌗", IsReviewRequired: false),
        new(MediaCategory.NightAndMood, "Night & Moody", "🌙", IsReviewRequired: false),
        new(MediaCategory.GoldenHour, "Golden Hour", "🌅", IsReviewRequired: false),
        new(MediaCategory.SkyAndSea, "Sky & Sea", "🌊", IsReviewRequired: false),
        new(MediaCategory.PortraitShots, "Portrait Shots", "👤", IsReviewRequired: false),
        new(MediaCategory.EverydayPhotos, "Everyday Photos", "📷", IsReviewRequired: false),
        new(MediaCategory.ReviewRequired, "Review Required", "⚠", IsReviewRequired: true),
    ];

    public static IReadOnlyList<CategoryDescriptor> OrderedPhotoCategories => PhotoCategories;

    public static CategoryDescriptor GetDescriptor(MediaCategory category)
    {
        foreach (CategoryDescriptor item in PhotoCategories)
        {
            if (item.Category == category)
            {
                return item;
            }
        }

        return PhotoCategories[^1];
    }

    public static string FormatCountBadgeText(int photoCount) =>
        Math.Max(0, photoCount).ToString(CultureInfo.InvariantCulture);

    public static double ComputeConfidenceBarWidth(
        float averageConfidence,
        bool isReviewRequired,
        double trackWidthPixels = DefaultConfidenceTrackWidthPixels)
    {
        if (isReviewRequired || !float.IsFinite(averageConfidence) || averageConfidence <= 0.0f)
        {
            return 0.0;
        }

        double clamped = Math.Clamp(averageConfidence, 0.0, 1.0);
        return Math.Round(clamped * trackWidthPixels, 1);
    }

    public static bool ShouldShowConfidenceBar(float averageConfidence, bool isReviewRequired) =>
        !isReviewRequired && float.IsFinite(averageConfidence) && averageConfidence > 0.0f;

    public static string FormatAverageConfidenceLabel(float averageConfidence, bool isReviewRequired)
    {
        if (!ShouldShowConfidenceBar(averageConfidence, isReviewRequired))
        {
            return string.Empty;
        }

        double percent = Math.Clamp(averageConfidence, 0.0f, 1.0f) * 100.0;
        return string.Create(CultureInfo.InvariantCulture, $"{percent:F0}% avg confidence");
    }

    public static string FormatAccessibilityName(string categoryName, int photoCount) =>
        string.Create(CultureInfo.InvariantCulture, $"{categoryName} — {Math.Max(0, photoCount)} photos");

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Concat(bytes.ToString(CultureInfo.InvariantCulture), " B");
        }

        double kb = bytes / 1024.0;
        if (kb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{kb:F1} KB");
        }

        double mb = kb / 1024.0;
        if (mb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{mb:F1} MB");
        }

        double gb = mb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gb:F2} GB");
    }
}

/// <summary>
/// Testable presentation logic backing left-panel category cards (`Task 3.5`).
/// </summary>
public sealed class CategoryCardLogic
{
    public CategoryCardLogic(MediaCategory category, int initialCount = 0, float averageConfidence = 0.0f)
    {
        CategoryDisplayInfo.CategoryDescriptor descriptor = CategoryDisplayInfo.GetDescriptor(category);
        Category = category;
        CategoryName = descriptor.DisplayName;
        CategoryIcon = descriptor.UnicodeIcon;
        IsReviewRequired = descriptor.IsReviewRequired;
        PhotoCount = Math.Max(0, initialCount);
        AverageConfidence = IsReviewRequired ? 0.0f : Math.Clamp(float.IsFinite(averageConfidence) ? averageConfidence : 0.0f, 0.0f, 1.0f);
    }

    public MediaCategory Category { get; }

    public string CategoryName { get; }

    public string CategoryIcon { get; }

    public bool IsReviewRequired { get; }

    public int PhotoCount { get; set; }

    public float AverageConfidence { get; set; }

    public bool IsSelected { get; set; }

    public string CountBadgeText => CategoryDisplayInfo.FormatCountBadgeText(PhotoCount);

    public bool ShowConfidenceBar => CategoryDisplayInfo.ShouldShowConfidenceBar(AverageConfidence, IsReviewRequired);

    public double ConfidenceBarWidth => CategoryDisplayInfo.ComputeConfidenceBarWidth(AverageConfidence, IsReviewRequired);

    public string ConfidenceLabel => CategoryDisplayInfo.FormatAverageConfidenceLabel(AverageConfidence, IsReviewRequired);

    public string AccessibilityName => CategoryDisplayInfo.FormatAccessibilityName(CategoryName, PhotoCount);
}
