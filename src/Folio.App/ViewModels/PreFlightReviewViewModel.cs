using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Folio.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Folio.App.ViewModels;

/// <summary>
/// ViewModel backing the Pre-Flight Review Modal (Design.md §5.4, Task 4.5A).
/// Enforces explicit user checkbox review before enabling "Organise Now".
/// </summary>
public sealed partial class PreFlightReviewViewModel : ObservableObject
{
    private static readonly Brush CopyModeBg = new SolidColorBrush(Color.FromArgb(0xFF, 0xEF, 0xF6, 0xFF));
    private static readonly Brush CopyModeFg = new SolidColorBrush(Color.FromArgb(0xFF, 0x1D, 0x4E, 0xD8));
    private static readonly Brush MoveModeBg = new SolidColorBrush(Color.FromArgb(0xFF, 0xFE, 0xF3, 0xC7));
    private static readonly Brush MoveModeFg = new SolidColorBrush(Color.FromArgb(0xFF, 0x92, 0x40, 0x0E));

    public event EventHandler<bool>? RequestClose;

    public PreFlightReviewViewModel(OrganisationPlanResult plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        Plan = plan;
        BatchId = plan.Batch.Id;
        OperationTypeDisplay = plan.Batch.Mode == OrganisationMode.Copy ? "Copy" : "Move";
        OperationWarning = plan.Batch.Mode == OrganisationMode.Move
            ? "Original files will be relocated. This can be undone from FOLIO's history."
            : "Original files will not be changed.";
        OperationBannerBackground = plan.Batch.Mode == OrganisationMode.Move ? MoveModeBg : CopyModeBg;
        OperationBannerForeground = plan.Batch.Mode == OrganisationMode.Move ? MoveModeFg : CopyModeFg;

        TotalFilesCount = plan.TotalFiles;
        TotalPhotosCount = plan.TotalPhotosCount;
        TotalVideosCount = plan.TotalVideosCount;
        TotalDuplicatesCount = plan.TotalDuplicatesCount;
        ReviewRequiredCount = plan.ReviewRequiredCount;
        ConflictUnresolvableCount = plan.ConflictUnresolvableCount;
        TotalSizeDisplay = CategoryDisplayInfo.FormatBytes(plan.TotalBytes);
        DestinationRootDisplay = plan.Batch.DestinationRootCanonicalPath;
        DestinationStructurePreview = string.Join(
            Environment.NewLine,
            plan.DestinationStructurePreview.Split(["\r\n", "\n"], StringSplitOptions.None).Take(10));

        PreFlightWarnings = plan.Warnings.Select(w => w.Message).ToList();
        PreFlightErrors = plan.Errors.Select(e => e.Message).ToList();
        HasInsufficientSpaceWarning = plan.Warnings.Any(w => w.Kind == PreFlightWarningKind.InsufficientSpace);
        HasSourceFilesChangedWarning = plan.Warnings.Any(w => w.Kind == PreFlightWarningKind.SourceFilesChanged);
        HasWarnings = PreFlightWarnings.Count > 0;
        HasErrors = PreFlightErrors.Count > 0;
        HasConflicts = ConflictUnresolvableCount > 0;

        CanApprovePlan = !HasErrors && plan.Batch.PlannedFileCount > 0 && ConflictUnresolvableCount < TotalFilesCount;

        ApproveAndOrganiseCommand = new RelayCommand(
            () =>
            {
                if (IsApproveEnabled)
                {
                    Approved = true;
                    RequestClose?.Invoke(this, true);
                }
            },
            () => IsApproveEnabled);

        CancelCommand = new RelayCommand(() =>
        {
            Approved = false;
            RequestClose?.Invoke(this, false);
        });
    }

    public OrganisationPlanResult Plan { get; }

    public Guid BatchId { get; }

    public string DialogTitle =>
        string.Create(CultureInfo.InvariantCulture, $"Ready to organise {TotalFilesCount:N0} files?");

    public string OperationTypeDisplay { get; }

    public string OperationWarning { get; }

    public string OperationModeSummary => $"{OperationTypeDisplay} mode — {OperationWarning}";

    public Brush OperationBannerBackground { get; }

    public Brush OperationBannerForeground { get; }

    public int TotalFilesCount { get; }

    public int TotalPhotosCount { get; }

    public int TotalVideosCount { get; }

    public int TotalDuplicatesCount { get; }

    public int ReviewRequiredCount { get; }

    public int ConflictUnresolvableCount { get; }

    public string TotalSizeDisplay { get; }

    public string DestinationRootDisplay { get; }

    public string DestinationStructurePreview { get; }

    public IReadOnlyList<string> PreFlightWarnings { get; }

    public IReadOnlyList<string> PreFlightErrors { get; }

    public bool HasWarnings { get; }

    public bool HasErrors { get; }

    public bool HasInsufficientSpaceWarning { get; }

    public bool HasSourceFilesChangedWarning { get; }

    public bool HasConflicts { get; }

    public string ConflictsSummaryText =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{ConflictUnresolvableCount:N0} files could not be assigned a destination and will be skipped.");

    public bool CanApprovePlan { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsApproveEnabled))]
    [NotifyCanExecuteChangedFor(nameof(ApproveAndOrganiseCommand))]
    public partial bool HasUserConfirmedReview { get; set; }

    public bool IsApproveEnabled => CanApprovePlan && HasUserConfirmedReview;

    public bool Approved { get; private set; }

    public IRelayCommand ApproveAndOrganiseCommand { get; }

    public IRelayCommand CancelCommand { get; }
}
