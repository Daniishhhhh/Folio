using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Security;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;

namespace Folio.App.Services;

/// <summary>
/// Manages the out-of-process <c>Folio.MediaWorker.exe</c> lifetime, Win32 Job Object limits,
/// host-side <see cref="HandleBrokerServer"/> pipe, and current-user worker IPC channel (Rules.md SEC-06, Task 5.4).
/// </summary>
public sealed partial class WorkerProcessManager : IWorkerChannel, IAuthorisedRootRegistry
{
    public const long WorkerMemoryLimitBytes = 512L * 1024L * 1024L;
    private static readonly TimeSpan GracefulExitTimeout = TimeSpan.FromSeconds(5);

    private readonly IRedactedLogger _logger;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private Process? _workerProcess;
    private SafeHandle? _jobHandle;
    private NamedPipeWorkerChannel? _channel;
    private HandleBrokerServer? _handleBroker;
    private string[] _authorisedRoots = [];
    private volatile bool _isWorkerAvailable;
    private volatile bool _stopping;
    private int _crashLogged;
    private bool _disposed;

    public WorkerProcessManager(IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public event EventHandler? WorkerAvailabilityChanged;

    public bool IsWorkerAvailable => _isWorkerAvailable && !_disposed && !_stopping;

    public bool IsConnected => IsWorkerAvailable && _channel is { IsConnected: true };

    public void SetAuthorisedRoots(IEnumerable<string> canonicalRoots)
    {
        ArgumentNullException.ThrowIfNull(canonicalRoots);
        _authorisedRoots = [.. canonicalRoots.Where(r => !string.IsNullOrWhiteSpace(r))];
        _handleBroker?.UpdateAuthorisedRoots(_authorisedRoots);
    }

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return false;
            }

            if (_workerProcess is { HasExited: false } && _channel is not null)
            {
                return true;
            }

            string? workerExePath = ResolveWorkerExecutablePath();
            if (workerExePath is null)
            {
                _logger.LogSafeWarning("MediaWorker executable was not found in application directory; thumbnails disabled.");
                SetAvailability(false);
                return false;
            }

            string pipeId = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);

            if (_handleBroker is null)
            {
                _handleBroker = new HandleBrokerServer(
                    expectedWorkerPidProvider: () => _workerProcess is { HasExited: false } p ? p.Id : null,
                    logger: _logger,
                    initialAuthorisedRoots: _authorisedRoots);
                _handleBroker.Start();
            }

            // ProcessStartInfo.UseShellExecute defaults to false on .NET; banned symbol analyzer disallows explicit setter.
            var startInfo = new ProcessStartInfo
            {
                FileName = workerExePath,
                Arguments = $"--pipe-id {pipeId} --broker-pipe {_handleBroker.PipeName}",
                WorkingDirectory = Path.GetDirectoryName(workerExePath) ?? AppContext.BaseDirectory,
                CreateNoWindow = true,
            };

            Process? started = Process.Start(startInfo);
            if (started is null)
            {
                _logger.LogSafeWarning("Failed to launch MediaWorker process; thumbnails disabled.");
                SetAvailability(false);
                return false;
            }

            started.EnableRaisingEvents = true;
            started.Exited += OnWorkerExited;

            _workerProcess = started;
            _stopping = false;
            Interlocked.Exchange(ref _crashLogged, 0);

            TryAttachJobObject(started);

            _channel = new NamedPipeWorkerChannel(pipeId, _logger);
            SetAvailability(!started.HasExited);

            _logger.LogSafeInfo("Started MediaWorker process (pid={0}).", started.Id);
            return IsWorkerAvailable;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public Task<ThumbnailResponse> RequestThumbnailAsync(
        ThumbnailRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        NamedPipeWorkerChannel? channel = _channel;
        if (!IsWorkerAvailable || channel is null)
        {
            return Task.FromResult(new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: "Thumbnail worker unavailable",
                GenerationDurationMs: 0));
        }

        return RequestThumbnailInternalAsync(channel, request, cancellationToken);
    }

    public Task<ClassificationTensorResponse> RequestTensorAsync(
        ClassificationTensorRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        NamedPipeWorkerChannel? channel = _channel;
        if (!IsWorkerAvailable || channel is null)
        {
            return Task.FromResult(new ClassificationTensorResponse(
                request.RequestId,
                Success: false,
                Float32Pixels: null,
                ErrorMessage: "Tensor worker unavailable",
                ExtractionDurationMs: 0));
        }

        return RequestTensorInternalAsync(channel, request, cancellationToken);
    }

    private static async Task<ThumbnailResponse> RequestThumbnailInternalAsync(
        NamedPipeWorkerChannel channel,
        ThumbnailRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await channel.RequestThumbnailAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return new ThumbnailResponse(
                request.RequestId,
                Success: false,
                JpegBytes: null,
                ErrorMessage: "Thumbnail worker unavailable",
                GenerationDurationMs: 0);
        }
    }

    private static async Task<ClassificationTensorResponse> RequestTensorInternalAsync(
        NamedPipeWorkerChannel channel,
        ClassificationTensorRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await channel.RequestTensorAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return new ClassificationTensorResponse(
                request.RequestId,
                Success: false,
                Float32Pixels: null,
                ErrorMessage: "Tensor worker unavailable",
                ExtractionDurationMs: 0);
        }
    }

    public async Task StopAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _stopping = true;
            SetAvailability(false);

            bool wasConnected = _channel is { IsConnected: true };
            if (_channel is not null)
            {
                await _channel.DisposeAsync().ConfigureAwait(false);
                _channel = null;
            }

            if (_workerProcess is not null)
            {
                _workerProcess.Exited -= OnWorkerExited;
                try
                {
                    if (!_workerProcess.HasExited)
                    {
                        if (!wasConnected)
                        {
                            // Worker is idle awaiting its first pipe connection; terminate immediately on app close.
                            _workerProcess.Kill(entireProcessTree: true);
                        }
                        else
                        {
                            using var waitCts = new CancellationTokenSource(GracefulExitTimeout);
                            try
                            {
                                await _workerProcess.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                if (!_workerProcess.HasExited)
                                {
                                    _workerProcess.Kill(entireProcessTree: true);
                                }
                            }
                        }
                    }
                }
                catch (InvalidOperationException)
                {
                    // Process handle already detached or exited.
                }
                finally
                {
                    _workerProcess.Dispose();
                    _workerProcess = null;
                }
            }

            _jobHandle?.Dispose();
            _jobHandle = null;

            if (_handleBroker is not null)
            {
                await _handleBroker.DisposeAsync().ConfigureAwait(false);
                _handleBroker = null;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private unsafe void TryAttachJobObject(Process workerProcess)
    {
        try
        {
            SafeFileHandle job = PInvoke.CreateJobObject(null, (string?)null);
            if (job.IsInvalid)
            {
                job.Dispose();
                _logger.LogSafeWarning("Unable to create Win32 Job Object for MediaWorker (win32={0}).", Marshal.GetLastWin32Error());
                return;
            }

            var extendedLimit = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            extendedLimit.BasicLimitInformation.LimitFlags =
                JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE |
                JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_PROCESS_MEMORY;
            extendedLimit.ProcessMemoryLimit = (nuint)WorkerMemoryLimitBytes;

            bool setOk;
            bool assignOk;
            bool jobRefAdded = false;
            bool procRefAdded = false;
            try
            {
                job.DangerousAddRef(ref jobRefAdded);
                workerProcess.SafeHandle.DangerousAddRef(ref procRefAdded);

                var jobHandleValue = new HANDLE(job.DangerousGetHandle());
                setOk = PInvoke.SetInformationJobObject(
                    jobHandleValue,
                    JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                    &extendedLimit,
                    (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));

                assignOk = PInvoke.AssignProcessToJobObject(
                    jobHandleValue,
                    new HANDLE(workerProcess.SafeHandle.DangerousGetHandle()));
            }
            finally
            {
                if (procRefAdded)
                {
                    workerProcess.SafeHandle.DangerousRelease();
                }

                if (jobRefAdded)
                {
                    job.DangerousRelease();
                }
            }

            if (!setOk)
            {
                _logger.LogSafeWarning("Failed to configure Win32 Job Object limits for MediaWorker (win32={0}).", Marshal.GetLastWin32Error());
            }

            if (!assignOk)
            {
                job.Dispose();
                _logger.LogSafeWarning("Unable to assign MediaWorker process to Win32 Job Object (win32={0}).", Marshal.GetLastWin32Error());
                return;
            }

            _jobHandle = job;
        }
        catch (InvalidOperationException)
        {
            _logger.LogSafeWarning("MediaWorker exited before Job Object assignment completed.");
        }
    }

    private void OnWorkerExited(object? sender, EventArgs e)
    {
        if (_stopping || _disposed)
        {
            return;
        }

        SetAvailability(false);
        if (Interlocked.Exchange(ref _crashLogged, 1) == 0)
        {
            int? exitCode = null;
            try
            {
                if (sender is Process proc && proc.HasExited)
                {
                    exitCode = proc.ExitCode;
                }
            }
            catch (InvalidOperationException)
            {
                // Ignore if process handle already closed.
            }

            _logger.LogSafeWarning("MediaWorker process exited unexpectedly (exitCode={0}); degrading without thumbnails.", exitCode);
        }
    }

    private void SetAvailability(bool available)
    {
        if (_isWorkerAvailable != available)
        {
            _isWorkerAvailable = available;
            WorkerAvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string? ResolveWorkerExecutablePath()
    {
        string localCandidate = Path.Join(AppContext.BaseDirectory, "Folio.MediaWorker.exe");
        if (File.Exists(localCandidate))
        {
            return localCandidate;
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        _lifecycleGate.Dispose();
    }
}
