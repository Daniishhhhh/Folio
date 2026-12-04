using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Folio.Core;

/// <summary>
/// Presentation logic for an individual duplicate group member ensuring only a sanitized
/// leaf filename is ever exposed in display strings (Rules.md PRIV-01, Task 4.2).
/// </summary>
public sealed class DuplicateMemberLogic
{
    public DuplicateMemberLogic(Guid scannedFileId, string canonicalPath, long byteSize)
    {
        ScannedFileId = scannedFileId;
        CanonicalPath = canonicalPath ?? string.Empty;
        FileName = ExtractLeafFileName(canonicalPath);
        ByteSize = Math.Max(0L, byteSize);
    }

    public Guid ScannedFileId { get; }

    /// <summary>
    /// Stored strictly for the backend organisation engine; never bound to UI text or logs.
    /// </summary>
    public string CanonicalPath { get; }

    public string FileName { get; }

    public long ByteSize { get; }

    public string FileSizeDisplay => CategoryDisplayInfo.FormatBytes(ByteSize);

    public bool IsKeeper { get; private set; }

    public void SetKeeperState(Guid? selectedKeeperFileId)
    {
        IsKeeper = selectedKeeperFileId.HasValue && selectedKeeperFileId.Value == ScannedFileId;
    }

    public static string ExtractLeafFileName(string? canonicalPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return string.Empty;
        }

        string trimmed = canonicalPath.Trim();
        int lastSep = trimmed.LastIndexOfAny(['\\', '/']);
        return lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
    }
}

/// <summary>
/// Testable presentation logic for expandable exact-duplicate clusters (Task 4.2).
/// </summary>
public sealed class DuplicateGroupLogic
{
    public DuplicateGroupLogic(
        Guid groupId,
        string sha256Hex,
        long fileSizeBytes,
        IReadOnlyList<DuplicateMemberLogic> members,
        OrganisationMode previewMode = OrganisationMode.Move,
        Guid? initialSelectedKeeperFileId = null)
    {
        ArgumentNullException.ThrowIfNull(members);

        GroupId = groupId;
        Sha256Hex = sha256Hex ?? string.Empty;
        FileSizeBytes = Math.Max(0L, fileSizeBytes);
        Members = members;
        PreviewMode = previewMode;
        SelectedKeeperFileId = initialSelectedKeeperFileId;
    }

    public Guid GroupId { get; }

    public string Sha256Hex { get; }

    public string Sha256Prefix12 => Sha256Hex.Length > 12 ? Sha256Hex[..12] : Sha256Hex;

    public long FileSizeBytes { get; }

    public int MemberCount => Members.Count;

    public long WastedBytes => Math.Max(0, MemberCount - 1) * FileSizeBytes;

    public string WastedBytesDisplay =>
        string.Create(CultureInfo.InvariantCulture, $"{CategoryDisplayInfo.FormatBytes(WastedBytes)} wasted");

    public string CopiesCountDisplay =>
        string.Create(CultureInfo.InvariantCulture, $"{MemberCount:N0} copies");

    public IReadOnlyList<DuplicateMemberLogic> Members { get; }

    public OrganisationMode PreviewMode { get; set; }

    private Guid? _selectedKeeperFileId;

    public Guid? SelectedKeeperFileId
    {
        get => _selectedKeeperFileId;
        set
        {
            _selectedKeeperFileId = value;
            foreach (DuplicateMemberLogic member in Members)
            {
                member.SetKeeperState(value);
            }
        }
    }

    public string KeeperDecisionNote
    {
        get
        {
            if (!SelectedKeeperFileId.HasValue)
            {
                return string.Empty;
            }

            DuplicateMemberLogic? keeper = null;
            foreach (DuplicateMemberLogic member in Members)
            {
                if (member.ScannedFileId == SelectedKeeperFileId.Value)
                {
                    keeper = member;
                    break;
                }
            }

            if (keeper is null)
            {
                return string.Empty;
            }

            string verb = PreviewMode == OrganisationMode.Copy ? "copied" : "moved";
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{keeper.FileName} will be kept. Others will be {verb} to Duplicates/Exact_Duplicates/ during organisation.");
        }
    }
}
