using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Folio.Core;
using Microsoft.UI.Xaml.Media;

namespace Folio.App.ViewModels;

/// <summary>
/// ViewModel for one file copy inside a duplicate group. Stores canonical path privately
/// for organisation execution while exposing strictly sanitized leaf filename in the UI (Task 4.2).
/// </summary>
public sealed partial class DuplicateMemberViewModel : ObservableObject
{
    private readonly DuplicateMemberLogic _logic;

    public DuplicateMemberViewModel(
        DuplicateMemberLogic logic,
        Action<Guid> selectAsKeeperCallback)
    {
        ArgumentNullException.ThrowIfNull(logic);
        ArgumentNullException.ThrowIfNull(selectAsKeeperCallback);

        _logic = logic;
        SelectAsKeeperCommand = new RelayCommand(() => selectAsKeeperCallback(ScannedFileId));
    }

    public Guid ScannedFileId => _logic.ScannedFileId;

    public string CanonicalPath => _logic.CanonicalPath;

    public string FileName => _logic.FileName;

    public string FileSizeDisplay => _logic.FileSizeDisplay;

    public IRelayCommand SelectAsKeeperCommand { get; }

    [ObservableProperty]
    public partial bool IsKeeper { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    public partial ImageSource? ThumbnailSource { get; set; }

    public bool HasThumbnail => ThumbnailSource is not null;

    public void SyncKeeperState(Guid? selectedKeeperFileId)
    {
        _logic.SetKeeperState(selectedKeeperFileId);
        IsKeeper = _logic.IsKeeper;
    }
}

/// <summary>
/// Expandable UI ViewModel representing an exact SHA-256 duplicate group with explicit
/// opt-in keeper selection (starts null; zero auto-selection and zero delete controls) (Task 4.2).
/// </summary>
public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    private readonly DuplicateGroupLogic _logic;
    private readonly Action<Guid, Guid>? _keeperChangedCallback;

    public DuplicateGroupViewModel(
        Guid groupId,
        string sha256Hex,
        long fileSizeBytes,
        IReadOnlyList<DuplicateMemberLogic> members,
        OrganisationMode previewMode,
        Guid? initialSelectedKeeperFileId,
        Action<Guid, Guid>? keeperChangedCallback = null,
        Func<Guid, ImageSource?>? lookupThumbnail = null)
    {
        ArgumentNullException.ThrowIfNull(members);

        _logic = new DuplicateGroupLogic(
            groupId,
            sha256Hex,
            fileSizeBytes,
            members,
            previewMode,
            initialSelectedKeeperFileId);
        _keeperChangedCallback = keeperChangedCallback;

        foreach (DuplicateMemberLogic member in members)
        {
            var memberVm = new DuplicateMemberViewModel(member, SelectKeeper)
            {
                IsKeeper = member.IsKeeper,
                ThumbnailSource = lookupThumbnail?.Invoke(member.ScannedFileId),
            };
            Members.Add(memberVm);
        }

        SelectedKeeperFileId = initialSelectedKeeperFileId;
        ToggleExpandedCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        SelectKeeperCommand = new RelayCommand<Guid>(SelectKeeper);
    }

    public Guid GroupId => _logic.GroupId;

    public string Sha256Hex => _logic.Sha256Hex;

    public string Sha256Prefix12 => _logic.Sha256Prefix12;

    public int MemberCount => _logic.MemberCount;

    public long FileSizeBytes => _logic.FileSizeBytes;

    public long WastedBytes => _logic.WastedBytes;

    public string CopiesCountDisplay => _logic.CopiesCountDisplay;

    public string WastedBytesDisplay => _logic.WastedBytesDisplay;

    public ObservableCollection<DuplicateMemberViewModel> Members { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandChevron))]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeeperSelected))]
    [NotifyPropertyChangedFor(nameof(KeeperDecisionNote))]
    public partial Guid? SelectedKeeperFileId { get; set; }

    public string ExpandChevron => IsExpanded ? "▾" : "▸";

    public bool HasKeeperSelected => SelectedKeeperFileId.HasValue;

    public string KeeperDecisionNote => _logic.KeeperDecisionNote;

    public IRelayCommand ToggleExpandedCommand { get; }

    public IRelayCommand<Guid> SelectKeeperCommand { get; }

    public void UpdatePreviewMode(OrganisationMode mode)
    {
        if (_logic.PreviewMode != mode)
        {
            _logic.PreviewMode = mode;
            OnPropertyChanged(nameof(KeeperDecisionNote));
        }
    }

    private void SelectKeeper(Guid fileId)
    {
        _logic.SelectedKeeperFileId = fileId;
        SelectedKeeperFileId = fileId;

        foreach (DuplicateMemberViewModel member in Members)
        {
            member.SyncKeeperState(fileId);
        }

        OnPropertyChanged(nameof(KeeperDecisionNote));
        _keeperChangedCallback?.Invoke(GroupId, fileId);
    }
}
