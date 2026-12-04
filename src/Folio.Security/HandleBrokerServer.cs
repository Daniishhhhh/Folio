using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Security.Authorization;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Threading;

namespace Folio.Security;

/// <summary>
/// Host-side Medium-IL broker hosting <c>FolioHandleBroker_{AppPid}</c> over
/// <see cref="PipeOptions.CurrentUserOnly"/> so the Low-IL <c>Folio.MediaWorker</c> process can obtain
/// validated read-only duplicated handles without calling <c>CreateFileW</c> on restricted paths (Task 5.4).
/// </summary>
public sealed class HandleBrokerServer : IAsyncDisposable
{
    public const int MaxBrokeredFileBytes = 20 * 1024 * 1024;
    private const uint FileGenericReadAccess = 0x00120089; // FILE_READ_DATA | FILE_READ_ATTRIBUTES | FILE_READ_EA | READ_CONTROL | SYNCHRONIZE
    private const uint SystemMandatoryLabelNoWriteUp = 0x1;

    private readonly string _pipeName;
    private readonly IRedactedLogger? _logger;
    private readonly Func<int?> _expectedWorkerPidProvider;
    private readonly bool _requireMatchingWorkerPid;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _rootsLock = new();

    private string[] _authorisedRoots;
    private Task? _acceptLoopTask;
    private long _duplicatedHandleCount;
    private bool _disposed;

    public HandleBrokerServer(
        Func<int?> expectedWorkerPidProvider,
        IRedactedLogger? logger = null,
        string? pipeNameOverride = null,
        IEnumerable<string>? initialAuthorisedRoots = null,
        bool requireMatchingWorkerPid = true)
    {
        ArgumentNullException.ThrowIfNull(expectedWorkerPidProvider);

        _expectedWorkerPidProvider = expectedWorkerPidProvider;
        _logger = logger;
        _requireMatchingWorkerPid = requireMatchingWorkerPid;
        _pipeName = string.IsNullOrWhiteSpace(pipeNameOverride)
            ? string.Create(CultureInfo.InvariantCulture, $"{NamedPipeWorkerChannel.HandleBrokerPipeNamePrefix}{Environment.ProcessId}")
            : pipeNameOverride.Trim();

        _authorisedRoots = initialAuthorisedRoots is null ? [] : NormalizeRoots(initialAuthorisedRoots);
    }

    public string PipeName => _pipeName;

    public long DuplicatedHandleCount => Interlocked.Read(ref _duplicatedHandleCount);

    public void UpdateAuthorisedRoots(IEnumerable<string> canonicalRoots)
    {
        ArgumentNullException.ThrowIfNull(canonicalRoots);
        string[] normalized = NormalizeRoots(canonicalRoots);
        lock (_rootsLock)
        {
            _authorisedRoots = normalized;
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_acceptLoopTask is not null)
        {
            return;
        }

        _acceptLoopTask = Task.Run(() => RunAcceptLoopAsync(_shutdownCts.Token));
    }

    /// <summary>
    /// Validates containment via <see cref="PathGuard"/>, opens a non-reparse read-only handle inside
    /// Medium IL, and duplicates it into <paramref name="targetProcessId"/> (exposed cleanly for direct security unit testing).
    /// </summary>
    public unsafe HandleTransferResponse ProcessTransferRequest(HandleTransferRequest request, uint targetProcessId)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.RequestedAccess != HandleAccessLevel.ReadOnly)
        {
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "Unsupported handle access mode");
        }

        if (string.IsNullOrWhiteSpace(request.CanonicalPath) || request.CanonicalPath.Contains('\0', StringComparison.Ordinal))
        {
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "Invalid handle transfer path");
        }

        string[] rootsSnapshot;
        lock (_rootsLock)
        {
            rootsSnapshot = _authorisedRoots;
        }

        if (rootsSnapshot.Length == 0)
        {
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "No authorised scan roots registered");
        }

        var pathGuard = new PathGuard(rootsSnapshot);
        if (!pathGuard.TryResolveSafe(request.CanonicalPath, out string verifiedCanonicalPath))
        {
            _logger?.LogSafeWarning("Rejected handle broker request for path outside authorised roots.");
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "Path outside authorised scan roots");
        }

        const FILE_FLAGS_AND_ATTRIBUTES openFlags =
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS |
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;

        using SafeFileHandle sourceHandle = PInvoke.CreateFile(
            verifiedCanonicalPath,
            FileGenericReadAccess,
            FILE_SHARE_MODE.FILE_SHARE_READ,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            openFlags,
            null);

        if (sourceHandle.IsInvalid)
        {
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "Source file could not be opened");
        }

        if (!PInvoke.GetFileInformationByHandle(sourceHandle, out BY_HANDLE_FILE_INFORMATION info))
        {
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "File metadata query failed");
        }

        bool isReparse = (info.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        bool isDirectory = (info.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY) != 0;
        if (isReparse || isDirectory)
        {
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "Directories and reparse points are disallowed");
        }

        long fileSize = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
        if (fileSize <= 0 || fileSize > MaxBrokeredFileBytes)
        {
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "File size exceeds broker bounds");
        }

        HANDLE targetProcess = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_DUP_HANDLE,
            false,
            targetProcessId);

        if (targetProcess.IsNull)
        {
            return new HandleTransferResponse(
                request.RequestId,
                Success: false,
                HandleValue: null,
                ErrorMessage: "Worker process handle unavailable");
        }

        bool sourceRefAdded = false;
        try
        {
            sourceHandle.DangerousAddRef(ref sourceRefAdded);
            HANDLE duplicatedHandle = HANDLE.Null;
            bool duplicated = PInvoke.DuplicateHandle(
                PInvoke.GetCurrentProcess(),
                new HANDLE(sourceHandle.DangerousGetHandle()),
                targetProcess,
                &duplicatedHandle,
                0,
                false,
                DUPLICATE_HANDLE_OPTIONS.DUPLICATE_SAME_ACCESS);

            if (!duplicated || duplicatedHandle.IsNull)
            {
                return new HandleTransferResponse(
                    request.RequestId,
                    Success: false,
                    HandleValue: null,
                    ErrorMessage: "Handle duplication failed");
            }

            Interlocked.Increment(ref _duplicatedHandleCount);
            return new HandleTransferResponse(
                request.RequestId,
                Success: true,
                HandleValue: (long)(nint)duplicatedHandle.Value,
                ErrorMessage: null);
        }
        finally
        {
            if (sourceRefAdded)
            {
                sourceHandle.DangerousRelease();
            }

            PInvoke.CloseHandle(targetProcess);
        }
    }

    private async Task RunAcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? serverPipe = null;
            try
            {
                serverPipe = new NamedPipeServerStream(
                    pipeName: _pipeName,
                    direction: PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    transmissionMode: PipeTransmissionMode.Byte,
                    options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                TryApplyLowIntegrityPipeLabel(serverPipe.SafePipeHandle);

                await serverPipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                await ServeBrokerClientAsync(serverPipe, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger?.LogSafeWarning("Handle broker pipe iteration reset ({0}).", ex.GetType().Name);
            }
            finally
            {
                if (serverPipe is not null)
                {
                    if (serverPipe.IsConnected)
                    {
                        try
                        {
                            serverPipe.Disconnect();
                        }
                        catch (IOException)
                        {
                            // Ignore closed client.
                        }
                    }

                    await serverPipe.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private async Task ServeBrokerClientAsync(NamedPipeServerStream serverPipe, CancellationToken cancellationToken)
    {
        if (!TryGetClientPid(serverPipe.SafePipeHandle, out uint clientPid))
        {
            return;
        }

        while (serverPipe.IsConnected && !cancellationToken.IsCancellationRequested)
        {
            HandleTransferRequest? request;
            try
            {
                request = await IpcFraming.ReadMessageAsync(
                    serverPipe,
                    FolioIpcJsonContext.Default.HandleTransferRequest,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
            {
                break;
            }

            if (request is null)
            {
                break;
            }

            HandleTransferResponse response;
            int? expectedWorkerPid = _expectedWorkerPidProvider();
            if (_requireMatchingWorkerPid && (!expectedWorkerPid.HasValue || (uint)expectedWorkerPid.Value != clientPid))
            {
                response = new HandleTransferResponse(
                    request.RequestId,
                    Success: false,
                    HandleValue: null,
                    ErrorMessage: "Unauthorized worker process identity");
            }
            else
            {
                response = ProcessTransferRequest(request, clientPid);
            }

            await IpcFraming.WriteMessageAsync(
                serverPipe,
                response,
                FolioIpcJsonContext.Default.HandleTransferResponse,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool TryGetClientPid(SafePipeHandle pipeHandle, out uint clientPid)
    {
        return PInvoke.GetNamedPipeClientProcessId(pipeHandle, out clientPid);
    }

    private unsafe void TryApplyLowIntegrityPipeLabel(SafePipeHandle pipeHandle)
    {
        byte[] lowSidBuffer = new byte[64];
        uint sidSize = (uint)lowSidBuffer.Length;
        fixed (byte* pLowSid = lowSidBuffer)
        {
            if (!PInvoke.CreateWellKnownSid(WELL_KNOWN_SID_TYPE.WinLowLabelSid, PSID.Null, new PSID(pLowSid), &sidSize))
            {
                _logger?.LogSafeWarning("Unable to construct WinLowLabelSid for broker pipe (win32={0}).", Marshal.GetLastWin32Error());
                return;
            }

            // Allocate SACL holding header + single SYSTEM_MANDATORY_LABEL_ACE (+ extra SID bytes).
            byte[] saclBuffer = new byte[128];
            fixed (byte* pSacl = saclBuffer)
            {
                ACL* aclPtr = (ACL*)pSacl;
                if (!PInvoke.InitializeAcl(aclPtr, (uint)saclBuffer.Length, ACE_REVISION.ACL_REVISION))
                {
                    _logger?.LogSafeWarning("InitializeAcl failed for broker pipe (win32={0}).", Marshal.GetLastWin32Error());
                    return;
                }

                if (!PInvoke.AddMandatoryAce(
                    ref *aclPtr,
                    ACE_REVISION.ACL_REVISION,
                    0,
                    SystemMandatoryLabelNoWriteUp,
                    new PSID(pLowSid)))
                {
                    _logger?.LogSafeWarning("AddMandatoryAce failed for broker pipe (win32={0}).", Marshal.GetLastWin32Error());
                    return;
                }

                bool refAdded = false;
                try
                {
                    pipeHandle.DangerousAddRef(ref refAdded);
                    WIN32_ERROR status = PInvoke.SetSecurityInfo(
                        new HANDLE(pipeHandle.DangerousGetHandle()),
                        SE_OBJECT_TYPE.SE_KERNEL_OBJECT,
                        OBJECT_SECURITY_INFORMATION.LABEL_SECURITY_INFORMATION,
                        PSID.Null,
                        PSID.Null,
                        null,
                        aclPtr);

                    if (status != WIN32_ERROR.ERROR_SUCCESS)
                    {
                        _logger?.LogSafeWarning("SetSecurityInfo(LowIL) failed on broker pipe (win32={0}).", (uint)status);
                    }
                }
                finally
                {
                    if (refAdded)
                    {
                        pipeHandle.DangerousRelease();
                    }
                }
            }
        }
    }

    private static string[] NormalizeRoots(IEnumerable<string> roots)
    {
        HashSet<string> unique = new(StringComparer.OrdinalIgnoreCase);
        var rootInspector = new PathGuard([]);
        foreach (string r in roots)
        {
            if (string.IsNullOrWhiteSpace(r))
            {
                continue;
            }

            string trimmed = r.Trim();
            if (rootInspector.TryInspectRootCandidate(trimmed, allowReparsePoints: false, out PathGuardResult res) &&
                !string.IsNullOrWhiteSpace(res.CanonicalPath))
            {
                unique.Add(res.CanonicalPath);
            }
            else
            {
                unique.Add(trimmed);
            }
        }

        return [.. unique];
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _shutdownCts.CancelAsync().ConfigureAwait(false);

        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // Best-effort accept loop shutdown.
            }
        }

        _shutdownCts.Dispose();
    }
}
