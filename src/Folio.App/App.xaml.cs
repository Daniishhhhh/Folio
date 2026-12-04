using System;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Folio.App.Controls;
using Folio.App.Services;
using Folio.App.ViewModels;
using Folio.Core;
using Folio.Inference;
using Folio.MediaInspect;
using Folio.Organisation;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Microsoft.UI.Xaml;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Folio.App;

/// <summary>
/// Application entry point wiring local SQLite persistence, redacted logging,
/// isolated thumbnail worker process, media inspection pipeline, and WinUI 3 shell.
/// </summary>
public sealed partial class App : Application, IDisposable
{
    private MainWindow? _mainWindow;
    private FileRedactedLogWriter? _logWriter;
    private WorkerProcessManager? _workerManager;
    private SemaphoreSlim? _sharedIpcGate;
    private RuntimePhotoClassifierProxy? _classifierProxy;
    private MainViewModel? _viewModel;
    private bool _disposed;

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Folio.Persistence.AppDataPaths appPaths = new();
        appPaths.EnsureDirectoriesCreated();

        _logWriter = new FileRedactedLogWriter(appPaths.LogsDirectory, "FOLIO");
        RedactedLogger logger = new(_logWriter);

        SqliteConnectionFactory connectionFactory = new(appPaths.DatabasePath);
        DatabaseMigrator migrator = new(connectionFactory, logger);
        RootFolderRepository rootRepo = new(connectionFactory);
        ScanSessionRepository sessionRepo = new(connectionFactory);
        ScannedFileRepository fileRepo = new(connectionFactory);
        ClassificationResultRepository classificationRepo = new(connectionFactory);
        DuplicateGroupRepository duplicateRepo = new(connectionFactory);
        OrganisationBatchRepository batchRepo = new(connectionFactory);

        FolderScannerService scannerService = new(sessionRepo, fileRepo, logger);
        DuplicateDetectionService duplicateService = new(sessionRepo, rootRepo, fileRepo, duplicateRepo, logger);
        OrganisationBatchPlanner batchPlanner = new(sessionRepo, rootRepo, fileRepo, classificationRepo, duplicateRepo, batchRepo, logger);
        OrganisationBatchExecutor batchExecutor = new(batchRepo, sessionRepo, rootRepo, classificationRepo, logger);
        UndoService undoService = new(batchRepo, logger);
        MagicByteInspector magicInspector = new();
        ImageMetadataExtractor imageExtractor = new();
        VideoMetadataExtractor videoExtractor = new();

        _workerManager = new WorkerProcessManager(logger);
        _sharedIpcGate = new SemaphoreSlim(4, 4);
        _classifierProxy = new RuntimePhotoClassifierProxy();

        MediaClassificationOrchestrator classificationOrchestrator = new(
            magicInspector,
            imageExtractor,
            videoExtractor,
            fileRepo,
            classificationRepo,
            logger,
            _classifierProxy,
            _workerManager,
            ipcConcurrencyGate: _sharedIpcGate,
            deferNonScreenshotPhotoAi: true);
        ScanOrchestrator scanOrchestrator = new(scannerService, classificationOrchestrator, logger, duplicateService);

        Func<Task<string?>> pickFolderAsync = async () =>
        {
            if (_mainWindow is null)
            {
                return null;
            }

            FolderPicker picker = new()
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_mainWindow));

            StorageFolder? selected = await picker.PickSingleFolderAsync();
            return selected?.Path;
        };

        _viewModel = new MainViewModel(
            rootRepo,
            fileRepo,
            scanOrchestrator,
            classificationOrchestrator,
            classificationRepo,
            duplicateRepo,
            batchRepo,
            batchPlanner,
            batchExecutor,
            undoService,
            _workerManager,
            logger,
            pickFolderAsync,
            _sharedIpcGate);

        _mainWindow = new MainWindow(_viewModel);
        _mainWindow.Closed += OnMainWindowClosed;
        _mainWindow.Activate();

        try
        {
            await migrator.InitializeAndMigrateAsync(CancellationToken.None).ConfigureAwait(true);
            await _workerManager.StartAsync(CancellationToken.None).ConfigureAwait(true);

            string bundledModelsDir = Path.Join(AppContext.BaseDirectory, "models");
            string bundledManifest = Path.Join(bundledModelsDir, "manifest.json");
            string localManifest = Path.Join(appPaths.ModelsDirectory, "manifest.json");
            if (File.Exists(bundledManifest) && !File.Exists(localManifest))
            {
                File.Copy(bundledManifest, localManifest);
            }

            (SigLipClassifier? classifier, bool isAvailable) = await Task.Run(
                () => SigLipClassifier.TryLoadVerifiedAsync(appPaths.ModelsDirectory, logger, preferDirectMl: true, CancellationToken.None),
                CancellationToken.None).ConfigureAwait(true);

            if (!isAvailable)
            {
                (classifier, isAvailable) = await Task.Run(
                    () => SigLipClassifier.TryLoadVerifiedAsync(bundledModelsDir, logger, preferDirectMl: true, CancellationToken.None),
                    CancellationToken.None).ConfigureAwait(true);
            }

            _classifierProxy.SetClassifier(classifier);

            await _viewModel.InitializeAsync(isAvailable, CancellationToken.None).ConfigureAwait(true);

            if (!isAvailable && _mainWindow?.Content?.XamlRoot is XamlRoot xamlRoot)
            {
                UserSettingsStore settingsStore = new(appPaths, logger);
                UserSettings settings = await settingsStore.LoadAsync(CancellationToken.None).ConfigureAwait(true);

                if (!settings.ModelAcquisitionDeclinedPermanently)
                {
                    using var downloadService = new ModelDownloadService(logger);
                    using var acqVm = new ModelAcquisitionViewModel(
                        downloadService,
                        settingsStore,
                        appPaths.ModelsDirectory,
                        async () =>
                        {
                            (SigLipClassifier? reloaded, bool loadedOk) = await Task.Run(
                                () => SigLipClassifier.TryLoadVerifiedAsync(appPaths.ModelsDirectory, logger, preferDirectMl: true, CancellationToken.None),
                                CancellationToken.None).ConfigureAwait(true);

                            if (loadedOk && reloaded is not null && _classifierProxy is not null && _viewModel is not null)
                            {
                                _classifierProxy.SetClassifier(reloaded);
                                _viewModel.SetClassificationAvailable(true);
                                return true;
                            }

                            return false;
                        });

                    var dialog = new ModelAcquisitionDialog(acqVm)
                    {
                        XamlRoot = xamlRoot,
                    };
                    await dialog.ShowAsync();
                }
            }
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogSafeError(ex, "Startup initialization failed.");
            _viewModel.StatusText = "Startup error — inspect local logs";
        }
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _viewModel?.Dispose();
        _viewModel = null;

        _classifierProxy?.Dispose();
        _classifierProxy = null;

        _sharedIpcGate?.Dispose();
        _sharedIpcGate = null;

        if (_workerManager is not null)
        {
            try
            {
                Task.Run(() => _workerManager.StopAsync()).Wait(TimeSpan.FromSeconds(6));
            }
            catch (AggregateException)
            {
                // Worker shutdown failure is non-fatal during application exit.
            }
            finally
            {
                _workerManager = null;
            }
        }

        _logWriter?.Dispose();
        _logWriter = null;
        GC.SuppressFinalize(this);
    }
}
