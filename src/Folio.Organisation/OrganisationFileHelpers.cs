using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Folio.Organisation;

internal readonly record struct ValidatedHandleMetadata(
    uint VolumeSerialNumber,
    ulong FileIndex,
    long ByteSize);

/// <summary>
/// Shared handle validation, reparse-point checking, chunked SHA-256 hashing,
/// destination writability probe, and free-space helpers inside <c>Folio.Organisation</c>.
/// </summary>
internal static class OrganisationFileHelpers
{
    public const long MaxHashFileBytes = 2L * 1024L * 1024L * 1024L;

    public static async Task<PathGuard> BuildSessionPathGuardAsync(
        Guid sessionId,
        IScanSessionRepository sessionRepository,
        IRootFolderRepository rootFolderRepository,
        CancellationToken cancellationToken)
    {
        HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);
        var rootInspector = new PathGuard([]);

        void TryAddAuthorisedRoot(string rawRootPath)
        {
            if (rootInspector.TryInspectRootCandidate(rawRootPath, allowReparsePoints: false, out PathGuardResult check) &&
                check.CanonicalPath is not null)
            {
                roots.Add(check.CanonicalPath);
            }
        }

        ScanSession? session = await sessionRepository.GetByIdAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is not null)
        {
            RootFolder? sessionRoot = await rootFolderRepository.GetByIdAsync(session.RootFolderId, cancellationToken).ConfigureAwait(false);
            if (sessionRoot is not null)
            {
                TryAddAuthorisedRoot(sessionRoot.CanonicalPath);
            }
        }

        IReadOnlyList<RootFolder> allRoots = await rootFolderRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        foreach (RootFolder root in allRoots)
        {
            if (root.IsEnabled)
            {
                TryAddAuthorisedRoot(root.CanonicalPath);
            }
        }

        return new PathGuard(roots, allowReparsePointsByDefault: false);
    }

    public static bool TryOpenValidatedReadHandle(
        string canonicalPath,
        [NotNullWhen(true)] out SafeFileHandle? handle,
        out ValidatedHandleMetadata metadata,
        out DuplicateHashErrorReason errorReason,
        out int win32Error)
    {
        handle = null;
        metadata = default;
        errorReason = DuplicateHashErrorReason.IoError;
        win32Error = 0;

        if (string.IsNullOrWhiteSpace(canonicalPath) || canonicalPath.Contains('\0', StringComparison.Ordinal))
        {
            errorReason = DuplicateHashErrorReason.PathGuardRejected;
            return false;
        }

        const uint fileReadDataAndAttrs = 0x00100081; // FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE
        const FILE_FLAGS_AND_ATTRIBUTES openFlags =
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS |
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;

        SafeFileHandle candidate = PInvoke.CreateFile(
            canonicalPath,
            fileReadDataAndAttrs,
            FILE_SHARE_MODE.FILE_SHARE_READ,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            openFlags,
            null);

        if (candidate.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            candidate.Dispose();
            errorReason = (WIN32_ERROR)win32Error is WIN32_ERROR.ERROR_ACCESS_DENIED or WIN32_ERROR.ERROR_SHARING_VIOLATION
                ? DuplicateHashErrorReason.AccessDenied
                : DuplicateHashErrorReason.IoError;
            return false;
        }

        if (!PInvoke.GetFileInformationByHandle(candidate, out BY_HANDLE_FILE_INFORMATION info))
        {
            win32Error = Marshal.GetLastWin32Error();
            candidate.Dispose();
            errorReason = DuplicateHashErrorReason.IoError;
            return false;
        }

        bool isReparse = (info.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        bool isDirectory = (info.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY) != 0;
        if (isReparse || isDirectory)
        {
            candidate.Dispose();
            errorReason = DuplicateHashErrorReason.ReparsePointBlocked;
            return false;
        }

        if (!PInvoke.GetFileSizeEx(candidate, out long actualSize))
        {
            win32Error = Marshal.GetLastWin32Error();
            candidate.Dispose();
            errorReason = DuplicateHashErrorReason.IoError;
            return false;
        }

        ulong fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
        metadata = new ValidatedHandleMetadata(info.dwVolumeSerialNumber, fileIndex, actualSize);
        handle = candidate;
        return true;
    }

    public static async Task<string> ComputeHandleSha256HexAsync(
        SafeFileHandle handle,
        long expectedByteSize,
        CancellationToken cancellationToken)
    {
        byte[] digest = await Sha256StreamHasher
            .ComputeHandleHashBytesAsync(handle, expectedByteSize, MaxHashFileBytes, cancellationToken)
            .ConfigureAwait(false);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Tests destination writability using Win32 <c>FILE_FLAG_DELETE_ON_CLOSE</c> so OS automatically
    /// removes the zero-byte probe file on handle disposal without invoking <see cref="File.Delete"/>.
    /// </summary>
    public static bool TryProbeDestinationWritable(string destCanonicalRoot, out int win32Error)
    {
        win32Error = 0;
        if (string.IsNullOrWhiteSpace(destCanonicalRoot) || !Directory.Exists(destCanonicalRoot))
        {
            return false;
        }

        string probePath = Path.Join(destCanonicalRoot, $".folio_write_probe_{Guid.NewGuid():N}.tmp");
        const uint genericWrite = 0x40000000;
        const FILE_FLAGS_AND_ATTRIBUTES probeFlags =
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_TEMPORARY |
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_DELETE_ON_CLOSE;

        using SafeFileHandle probeHandle = PInvoke.CreateFile(
            probePath,
            genericWrite,
            FILE_SHARE_MODE.FILE_SHARE_NONE,
            null,
            FILE_CREATION_DISPOSITION.CREATE_NEW,
            probeFlags,
            null);

        if (probeHandle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        return true;
    }

    public static bool TryQueryDiskFreeBytes(string destCanonicalRoot, out ulong freeBytesAvailable)
    {
        freeBytesAvailable = 0;
        if (string.IsNullOrWhiteSpace(destCanonicalRoot))
        {
            return false;
        }

        if (!PInvoke.GetDiskFreeSpaceEx(destCanonicalRoot, out ulong available, out _, out _))
        {
            return false;
        }

        freeBytesAvailable = available;
        return true;
    }

    public static bool IsSameOrDescendantPath(string candidateCanonical, string parentCanonical)
    {
        string normalizedCandidate = TrimTrailingSlashKeepingRoot(candidateCanonical);
        string normalizedParent = TrimTrailingSlashKeepingRoot(parentCanonical);

        if (string.Equals(normalizedCandidate, normalizedParent, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string prefix = normalizedParent.EndsWith('\\')
            ? normalizedParent
            : string.Concat(normalizedParent, @"\");

        return normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsProtectedSystemDirectory(string canonicalPath)
    {
        string windowsDir = NormalizeFolderWithGuard(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        string programFiles = NormalizeFolderWithGuard(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        string programFilesX86 = NormalizeFolderWithGuard(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        string programData = NormalizeFolderWithGuard(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

        string[] blockedRoots = [windowsDir, programFiles, programFilesX86, programData];
        foreach (string blocked in blockedRoots)
        {
            if (!string.IsNullOrEmpty(blocked) && IsSameOrDescendantPath(canonicalPath, blocked))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<string> CopyStreamCreateNewAndComputeSha256Async(
        SafeFileHandle sourceHandle,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceHandle);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        const int bufferBytes = 64 * 1024;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(bufferBytes);

        try
        {
            await using (var writeStream = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferBytes,
                useAsync: true))
            {
                long offset = 0;
                while (true)
                {
                    int read = await RandomAccess
                        .ReadAsync(sourceHandle, buffer.AsMemory(0, bufferBytes), offset, cancellationToken)
                        .ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await writeStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    offset += read;
                }

                await writeStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                writeStream.Flush(flushToDisk: true);
            }

            if (!TryOpenValidatedReadHandle(
                destinationPath,
                out SafeFileHandle? verifyHandle,
                out ValidatedHandleMetadata destMeta,
                out _,
                out _))
            {
                throw new IOException("Failed opening created destination file for SHA-256 verification.");
            }

            using (verifyHandle)
            {
                return await ComputeHandleSha256HexAsync(verifyHandle, destMeta.ByteSize, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static string NormalizeFolderWithGuard(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var guard = new PathGuard([]);
        return guard.TryInspectRootCandidate(path, allowReparsePoints: true, out PathGuardResult res) && res.CanonicalPath is not null
            ? res.CanonicalPath
            : path;
    }

    private static string TrimTrailingSlashKeepingRoot(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length <= 7 && path[5] == ':' && path[6] == '\\')
        {
            return path;
        }

        return path.TrimEnd('\\', '/');
    }
}
