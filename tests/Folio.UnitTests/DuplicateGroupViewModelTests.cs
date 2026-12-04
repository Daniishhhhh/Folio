using System;
using System.Collections.Generic;
using Folio.Core;
using Xunit;

namespace Folio.UnitTests;

public sealed class DuplicateGroupViewModelTests
{
    [Fact]
    public void DuplicateGroupLogic_ComputesWastedBytesAndTogglesIsKeeperCorrectly()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();

        List<DuplicateMemberLogic> members =
        [
            new(id1, @"\\?\C:\Users\Alice\Pictures\Trip\IMG_001.jpg", 2048),
            new(id2, @"\\?\C:\Users\Alice\Pictures\Backup\IMG_001_copy.jpg", 2048),
            new(id3, @"\\?\D:\Archive\IMG_001.jpg", 2048),
        ];

        var group = new DuplicateGroupLogic(
            Guid.NewGuid(),
            "abcdef0123456789abcdef0123456789abcdef0123456789abcdef01234567",
            2048,
            members,
            OrganisationMode.Move);

        Assert.Equal(4096, group.WastedBytes);
        Assert.Equal("abcdef012345", group.Sha256Prefix12);
        Assert.Null(group.SelectedKeeperFileId);
        Assert.All(group.Members, m => Assert.False(m.IsKeeper));

        group.SelectedKeeperFileId = id2;
        Assert.False(group.Members[0].IsKeeper);
        Assert.True(group.Members[1].IsKeeper);
        Assert.False(group.Members[2].IsKeeper);
        Assert.Contains("IMG_001_copy.jpg will be kept", group.KeeperDecisionNote, StringComparison.Ordinal);
        Assert.Contains("will be moved to Duplicates/Exact_Duplicates/", group.KeeperDecisionNote, StringComparison.Ordinal);

        group.SelectedKeeperFileId = id1;
        Assert.True(group.Members[0].IsKeeper);
        Assert.False(group.Members[1].IsKeeper);

        group.PreviewMode = OrganisationMode.Copy;
        Assert.Contains("will be copied to Duplicates/Exact_Duplicates/", group.KeeperDecisionNote, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateMemberLogic_FileNameAndNotesContainNoPathSeparators()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        string fullWindowsPath = @"\\?\C:\Users\SecretName\PrivateDocs\Vacation\photo_0042.jpg";

        var m1 = new DuplicateMemberLogic(id1, fullWindowsPath, 1024);
        var m2 = new DuplicateMemberLogic(id2, @"\\?\C:\Other\folder\photo_0042.jpg", 1024);
        var group = new DuplicateGroupLogic(Guid.NewGuid(), "1234567890abcdef", 1024, [m1, m2], OrganisationMode.Copy, id1);

        Assert.Equal("photo_0042.jpg", m1.FileName);
        Assert.DoesNotContain("\\", m1.FileName, StringComparison.Ordinal);
        Assert.DoesNotContain("/", m1.FileName, StringComparison.Ordinal);
        Assert.DoesNotContain(":", m1.FileName, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretName", m1.FileName, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretName", group.KeeperDecisionNote, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", group.KeeperDecisionNote, StringComparison.Ordinal);
        Assert.DoesNotContain(":", group.KeeperDecisionNote, StringComparison.Ordinal);
    }
}
