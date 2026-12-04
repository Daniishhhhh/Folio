using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Folio.Core;
using Folio.Persistence;

namespace Folio.App.ViewModels;

/// <summary>
/// ViewModel orchestrating explicit informed consent, download progress, integrity verification,
/// and persistent refusal state for first-launch photo classification model acquisition (Task 4.3).
/// </summary>
public sealed partial class ModelAcquisitionViewModel : ObservableObject, IDisposable
{
    private const double BytesPerMegabyte = 1024.0 * 1024.0;

    private readonly IModelDownloadService _downloadService;
    private readonly IUserSettingsStore _settingsStore;
    private readonly string _modelsDirectory;
    private readonly Func<Task<bool>> _onModelsReadyAsync;

    private CancellationTokenSource? _downloadCts;

    public event EventHandler? RequestClose;

    public ModelAcquisitionViewModel(
        IModelDownloadService downloadService,
        IUserSettingsStore settingsStore,
        string modelsDirectory,
        Func<Task<bool>> onModelsReadyAsync,
        double initialTotalMb = 350.0)
    {
        ArgumentNullException.ThrowIfNull(downloadService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsDirectory);
        ArgumentNullException.ThrowIfNull(onModelsReadyAsync);

        _downloadService = downloadService;
        _settingsStore = settingsStore;
        _modelsDirectory = modelsDirectory;
        _onModelsReadyAsync = onModelsReadyAsync;
        TotalMB = initialTotalMb > 0 ? initialTotalMb : 350.0;
        State = ModelAcquisitionState.AwaitingUserDecision;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDownloading))]
    [NotifyPropertyChangedFor(nameof(IsVerifying))]
    [NotifyPropertyChangedFor(nameof(ShowProgressSection))]
    [NotifyPropertyChangedFor(nameof(ShowErrorSection))]
    [NotifyPropertyChangedFor(nameof(CanDecide))]
    [NotifyPropertyChangedFor(nameof(ShowDownloadButton))]
    [NotifyPropertyChangedFor(nameof(ShowRetryButton))]
    [NotifyCanExecuteChangedFor(nameof(AcceptAndDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeclineThisSessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeclinePermanentlyCommand))]
    public partial ModelAcquisitionState State { get; set; }

    [ObservableProperty]
    public partial double DownloadProgressPercent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressMbDisplay))]
    public partial double DownloadedMB { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressMbDisplay))]
    public partial double TotalMB { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDecide))]
    [NotifyCanExecuteChangedFor(nameof(AcceptAndDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeclineThisSessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeclinePermanentlyCommand))]
    public partial bool IsDownloadInProgress { get; set; }

    public bool IsDownloading => State == ModelAcquisitionState.Downloading;

    public bool IsVerifying => State == ModelAcquisitionState.VerifyingIntegrity;

    public bool ShowProgressSection => State is ModelAcquisitionState.Downloading or ModelAcquisitionState.VerifyingIntegrity;

    public bool ShowErrorSection => State == ModelAcquisitionState.Failed && !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool CanDecide => !IsDownloadInProgress;

    public bool ShowDownloadButton => State != ModelAcquisitionState.Failed;

    public bool ShowRetryButton => State == ModelAcquisitionState.Failed;

    public string ProgressMbDisplay =>
        string.Create(CultureInfo.InvariantCulture, $"{DownloadedMB:F1} / {TotalMB:F1} MB");

    [RelayCommand(CanExecute = nameof(CanDecide))]
    private async Task AcceptAndDownloadAsync()
    {
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        CancellationToken ct = _downloadCts.Token;

        ErrorMessage = null;
        DownloadedMB = 0.0;
        DownloadProgressPercent = 0.0;
        IsDownloadInProgress = true;
        State = ModelAcquisitionState.Downloading;

        var progress = new Progress<ModelDownloadProgress>(update =>
        {
            if (update.TotalBytes > 0)
            {
                TotalMB = update.TotalBytes / BytesPerMegabyte;
                DownloadedMB = update.BytesReceived / BytesPerMegabyte;
                DownloadProgressPercent = Math.Clamp((double)update.BytesReceived / update.TotalBytes * 100.0, 0.0, 100.0);
                if (update.BytesReceived >= update.TotalBytes)
                {
                    State = ModelAcquisitionState.VerifyingIntegrity;
                }
            }
            else
            {
                DownloadedMB = update.BytesReceived / BytesPerMegabyte;
            }
        });

        try
        {
            ModelDownloadResult result = await Task.Run(
                () => _downloadService.DownloadAsync(_modelsDirectory, progress, ct),
                ct).ConfigureAwait(true);

            if (!result.Success)
            {
                State = ModelAcquisitionState.Failed;
                ErrorMessage = result.ErrorMessage ?? "Model download failed verification.";
                return;
            }

            State = ModelAcquisitionState.VerifyingIntegrity;
            DownloadProgressPercent = 100.0;

            bool loaded = await _onModelsReadyAsync().ConfigureAwait(true);
            if (!loaded)
            {
                State = ModelAcquisitionState.Failed;
                ErrorMessage = "Downloaded models could not be initialized.";
                return;
            }

            State = ModelAcquisitionState.Ready;
            RequestClose?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            State = ModelAcquisitionState.UserDeclinedThisSession;
            RequestClose?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsDownloadInProgress = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanDecide))]
    private void DeclineThisSession()
    {
        State = ModelAcquisitionState.UserDeclinedThisSession;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanDecide))]
    private async Task DeclinePermanentlyAsync()
    {
        await _settingsStore.SaveAsync(
            new UserSettings(ModelAcquisitionDeclinedPermanently: true, LastModelAcquisitionPromptVersion: "siglip-v1"),
            CancellationToken.None).ConfigureAwait(true);

        State = ModelAcquisitionState.UserDeclinedPermanently;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    public void CancelDownloadIfRunning()
    {
        _downloadCts?.Cancel();
    }

    public void Dispose()
    {
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = null;
    }
}
