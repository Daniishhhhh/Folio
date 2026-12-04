using System;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Folio.Core;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Folio.App.ViewModels;

/// <summary>
/// Presentation row for completed/partial/failed organisation batches in the Right Panel History section (Task 4.6C).
/// </summary>
public sealed partial class BatchHistoryItemViewModel : ObservableObject
{
    private static readonly Brush SuccessBg = new SolidColorBrush(Color.FromArgb(0xFF, 0xF0, 0xFD, 0xF4));
    private static readonly Brush SuccessFg = new SolidColorBrush(Color.FromArgb(0xFF, 0x15, 0x80, 0x3D));
    private static readonly Brush WarningBg = new SolidColorBrush(Color.FromArgb(0xFF, 0xFE, 0xF3, 0xC7));
    private static readonly Brush WarningFg = new SolidColorBrush(Color.FromArgb(0xFF, 0x92, 0x40, 0x0E));
    private static readonly Brush FailedBg = new SolidColorBrush(Color.FromArgb(0xFF, 0xFE, 0xF2, 0xF2));
    private static readonly Brush FailedFg = new SolidColorBrush(Color.FromArgb(0xFF, 0xB9, 0x1C, 0x1C));
    private static readonly Brush NeutralBg = new SolidColorBrush(Color.FromArgb(0xFF, 0xF0, 0xED, 0xE8));
    private static readonly Brush NeutralFg = new SolidColorBrush(Color.FromArgb(0xFF, 0x52, 0x52, 0x5B));

    public BatchHistoryItemViewModel(
        OrganisationBatch batch,
        Action<OrganisationBatch> undoCallback)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(undoCallback);

        Batch = batch;
        BatchId = batch.Id;
        Mode = batch.Mode;
        Status = batch.Status;

        DateTimeOffset timestamp = batch.CompletedAtUtc ?? batch.CreatedAtUtc;
        string dateStr = timestamp.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture);
        SummaryText = string.Create(
            CultureInfo.InvariantCulture,
            $"{batch.Mode} · {batch.CompletedFileCount:N0} files · {dateStr}");

        (StatusText, StatusBackground, StatusForeground) = batch.Status switch
        {
            BatchStatus.Completed => ("Done", SuccessBg, SuccessFg),
            BatchStatus.PartialFailure => ("Partial", WarningBg, WarningFg),
            BatchStatus.Failed => ("Failed", FailedBg, FailedFg),
            BatchStatus.Undone => ("Undone", NeutralBg, NeutralFg),
            BatchStatus.UndoFailed => ("Undo Err", FailedBg, FailedFg),
            _ => (batch.Status.ToString(), NeutralBg, NeutralFg),
        };

        CanUndo = batch.Status is BatchStatus.Completed or BatchStatus.PartialFailure &&
                  batch.CompletedFileCount > 0;
        UndoCommand = new RelayCommand(() => undoCallback(Batch), () => CanUndo);
    }

    public OrganisationBatch Batch { get; }

    public Guid BatchId { get; }

    public OrganisationMode Mode { get; }

    public BatchStatus Status { get; }

    public string SummaryText { get; }

    public string StatusText { get; }

    public Brush StatusBackground { get; }

    public Brush StatusForeground { get; }

    public bool CanUndo { get; }

    public IRelayCommand UndoCommand { get; }
}
