using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Folio.Core;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Folio.Security;

/// <summary>
/// Win32 handle-based path canonicalization and reparse-point guard (Rules.md CODE-01, SEC-01).
/// Never relies on string manipulation alone and never opens reparse targets implicitly.
/// </summary>
public sealed class PathGuard : IPathGuard
{
    private readonly string[] _canonicalRoots;
    private readonly bool _allowReparsePointsByDefault;

    public PathGuard(IEnumerable<string> authorisedCanonicalRoots, bool allowReparsePointsByDefault = false)
    {
        ArgumentNullException.ThrowIfNull(authorisedCanonicalRoots);

        HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);
        foreach (string root in authorisedCanonicalRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string normalized = TrimTrailingSeparatorPreservingDriveRoot(root);
            roots.Add(normalized);
        }

        _canonicalRoots = [.. roots];
        _allowReparsePointsByDefault = allowReparsePointsByDefault;
    }

    public bool TryResolveSafe(string rawPath, out string canonicalPath)
    {
        bool ok = TryResolveSafe(rawPath, _allowReparsePointsByDefault, out PathGuardResult result);
        canonicalPath = result.CanonicalPath ?? string.Empty;
        return ok;
    }

    public bool TryResolveSafe(string rawPath, bool allowReparsePoints, out PathGuardResult result)
    {
        if (!TryInspectHandle(rawPath, allowReparsePoints, out result))
        {
            return false;
        }

        if (!IsWithinAuthorisedRoots(result.CanonicalPath!))
        {
            result = PathGuardResult.Failure(PathGuardError.OutsideAuthorisedRoots);
            return false;
        }

        return true;
    }

    public bool TryInspectRootCandidate(string rawRootPath, bool allowReparsePoints, out PathGuardResult result)
    {
        if (!TryInspectHandle(rawRootPath, allowReparsePoints, out result))
        {
            return false;
        }

        if (result.Identity is null || !result.Identity.IsDirectory)
        {
            result = PathGuardResult.Failure(PathGuardError.NotFound);
            return false;
        }

        return true;
    }

    public bool IsWithinAuthorisedRoots(string canonicalPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath) || _canonicalRoots.Length == 0)
        {
            return false;
        }

        string candidate = TrimTrailingSeparatorPreservingDriveRoot(canonicalPath);
        foreach (string root in _canonicalRoots)
        {
            if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string prefixWithSeparator = root.EndsWith('\\') ? root : string.Concat(root, "\\");
            if (candidate.StartsWith(prefixWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryInspectHandle(string rawPath, bool allowReparsePoints, out PathGuardResult result)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains('\0', StringComparison.Ordinal))
        {
            result = PathGuardResult.Failure(PathGuardError.InvalidInput);
            return false;
        }

        if (!Path.IsPathFullyQualified(rawPath))
        {
            result = PathGuardResult.Failure(PathGuardError.InvalidInput);
            return false;
        }

        if (ContainsDotDotSegment(rawPath))
        {
            result = PathGuardResult.Failure(PathGuardError.InvalidInput);
            return false;
        }

        string openTarget = PrepareWin32OpenPath(rawPath);

        const uint fileReadAttributesAndSynchronize = 0x00100080; // FILE_READ_ATTRIBUTES | SYNCHRONIZE
        const FILE_SHARE_MODE shareMode = FILE_SHARE_MODE.FILE_SHARE_READ;
        const FILE_FLAGS_AND_ATTRIBUTES openFlags =
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS |
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;

        using SafeFileHandle handle = PInvoke.CreateFile(
            openTarget,
            fileReadAttributesAndSynchronize,
            shareMode,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            openFlags,
            null);

        if (handle.IsInvalid)
        {
            int win32Err = Marshal.GetLastWin32Error();
            result = PathGuardResult.Failure(MapWin32Error(win32Err), win32Err);
            return false;
        }

        if (!PInvoke.GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION fileInfo))
        {
            int win32Err = Marshal.GetLastWin32Error();
            result = PathGuardResult.Failure(MapWin32Error(win32Err), win32Err);
            return false;
        }

        bool isReparsePoint = (fileInfo.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        if (isReparsePoint && !allowReparsePoints)
        {
            result = PathGuardResult.Failure(PathGuardError.ReparsePointBlocked);
            return false;
        }

        if (!TryGetFinalPath(handle, out string? finalPath, out int pathErr))
        {
            result = PathGuardResult.Failure(MapWin32Error(pathErr), pathErr);
            return false;
        }

        string canonical = TrimTrailingSeparatorPreservingDriveRoot(finalPath!);
        bool isDirectory = (fileInfo.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY) != 0;
        long byteSize = isDirectory ? 0L : (((long)fileInfo.nFileSizeHigh << 32) | fileInfo.nFileSizeLow);
        ulong fileIndex = ((ulong)fileInfo.nFileIndexHigh << 32) | fileInfo.nFileIndexLow;
        DateTimeOffset createdUtc = FileTimeToUtc(fileInfo.ftCreationTime);
        DateTimeOffset modifiedUtc = FileTimeToUtc(fileInfo.ftLastWriteTime);

        SafeFileIdentity identity = new(
            canonical,
            fileInfo.dwVolumeSerialNumber,
            fileIndex,
            byteSize,
            createdUtc,
            modifiedUtc,
            isDirectory,
            isReparsePoint);

        result = new PathGuardResult(true, canonical, identity, PathGuardError.None, 0);
        return true;
    }

    private static bool TryGetFinalPath(SafeFileHandle handle, out string? finalPath, out int win32Error)
    {
        char[] rented = ArrayPool<char>.Shared.Rent(1024);
        try
        {
            while (true)
            {
                uint length = PInvoke.GetFinalPathNameByHandle(
                    handle,
                    rented.AsSpan(),
                    GETFINALPATHNAMEBYHANDLE_FLAGS.VOLUME_NAME_DOS);

                if (length == 0)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    finalPath = null;
                    return false;
                }

                if (length < rented.Length)
                {
                    finalPath = new string(rented, 0, (int)length);
                    win32Error = 0;
                    return true;
                }

                if (length > 32768)
                {
                    win32Error = (int)WIN32_ERROR.ERROR_FILENAME_EXCED_RANGE;
                    finalPath = null;
                    return false;
                }

                int nextSize = (int)length + 1;
                ArrayPool<char>.Shared.Return(rented);
                rented = ArrayPool<char>.Shared.Rent(nextSize);
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static string PrepareWin32OpenPath(string rawPath)
    {
        if (rawPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return rawPath;
        }

        if (rawPath.Length >= 248)
        {
            if (rawPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return string.Concat(@"\\?\UNC\", rawPath.AsSpan(2));
            }

            return string.Concat(@"\\?\", rawPath);
        }

        return rawPath;
    }

    private static bool ContainsDotDotSegment(string path)
    {
        ReadOnlySpan<char> span = path.AsSpan();
        int start = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '\\' || span[i] == '/')
            {
                ReadOnlySpan<char> segment = span.Slice(start, i - start);
                if (segment.SequenceEqual(".."))
                {
                    return true;
                }

                start = i + 1;
            }
        }

        return false;
    }

    private static string TrimTrailingSeparatorPreservingDriveRoot(string path)
    {
        if (path.Length <= 3)
        {
            return path;
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length <= 7 && path[5] == ':' && path[6] == '\\')
        {
            return path;
        }

        return path.TrimEnd('\\', '/');
    }

    private static DateTimeOffset FileTimeToUtc(System.Runtime.InteropServices.ComTypes.FILETIME fileTime)
    {
        long ticks = ((long)(uint)fileTime.dwHighDateTime << 32) | (uint)fileTime.dwLowDateTime;
        if (ticks <= 0)
        {
            return DateTimeOffset.UnixEpoch;
        }

        return DateTimeOffset.FromFileTime(ticks).ToUniversalTime();
    }

    private static PathGuardError MapWin32Error(int win32Error) =>
        (WIN32_ERROR)win32Error switch
        {
            WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND => PathGuardError.NotFound,
            WIN32_ERROR.ERROR_ACCESS_DENIED or WIN32_ERROR.ERROR_SHARING_VIOLATION => PathGuardError.AccessDenied,
            WIN32_ERROR.ERROR_FILENAME_EXCED_RANGE or WIN32_ERROR.ERROR_BUFFER_OVERFLOW => PathGuardError.PathTooLong,
            WIN32_ERROR.ERROR_INVALID_NAME or WIN32_ERROR.ERROR_BAD_PATHNAME => PathGuardError.InvalidInput,
            _ => PathGuardError.OsFailure
        };
}
