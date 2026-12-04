using System;
using System.Collections.Generic;
using System.IO;
using Folio.Organisation;
using Xunit;

namespace Folio.UnitTests;

public sealed class OrganisationBatchPlannerTests : IDisposable
{
    private readonly string _tempDirectory;

    public OrganisationBatchPlannerTests()
    {
        _tempDirectory = Directory.CreateTempSubdirectory("folio_plan_unit_").FullName;
    }

    [Fact]
    public void TryAllocateNonCollidingPath_WhenCollisionExists_ProducesSuffixOne()
    {
        string existing = Path.Join(_tempDirectory, "IMG_0104.jpg");
        File.WriteAllBytes(existing, [1, 2, 3]);

        HashSet<string> reserved = new(StringComparer.OrdinalIgnoreCase);
        bool ok1 = OrganisationBatchPlanner.TryAllocateNonCollidingPath(
            _tempDirectory,
            "IMG_0104.jpg",
            reserved,
            out string dest1,
            out bool renamed1,
            out string name1);

        Assert.True(ok1);
        Assert.True(renamed1);
        Assert.Equal("IMG_0104_1.jpg", name1);
        Assert.Equal(Path.Join(_tempDirectory, "IMG_0104_1.jpg"), dest1);

        bool ok2 = OrganisationBatchPlanner.TryAllocateNonCollidingPath(
            _tempDirectory,
            "IMG_0104.jpg",
            reserved,
            out _,
            out bool renamed2,
            out string name2);

        Assert.True(ok2);
        Assert.True(renamed2);
        Assert.Equal("IMG_0104_2.jpg", name2);
    }

    [Fact]
    public void TryAllocateNonCollidingPath_When999CollisionsExist_ReturnsConflictUnresolvableFalse()
    {
        HashSet<string> reserved = new(StringComparer.OrdinalIgnoreCase)
        {
            Path.Join(_tempDirectory, "photo.jpg")
        };
        for (int n = 1; n <= OrganisationBatchPlanner.MaxCollisionSuffix; n++)
        {
            reserved.Add(Path.Join(_tempDirectory, $"photo_{n}.jpg"));
        }

        bool ok = OrganisationBatchPlanner.TryAllocateNonCollidingPath(
            _tempDirectory,
            "photo.jpg",
            reserved,
            out string plannedDest,
            out bool renamed,
            out string resolvedName);

        Assert.False(ok);
        Assert.False(renamed);
        Assert.Equal(string.Empty, plannedDest);
        Assert.Equal(string.Empty, resolvedName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
