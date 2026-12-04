using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Folio.MediaInspect;

internal static class SafeReadHandleOpener
{
    public static bool TryOpenNonReparseReadFile(string canonicalPath, out SafeFileHandle? handle, out bool isAccessOrIoError)
    {
        handle = null;
        isAccessOrIoError = false;

        if (string.IsNullOrWhiteSpace(canonicalPath) || canonicalPath.Contains('\0', StringComparison.Ordinal))
        {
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
            candidate.Dispose();
            isAccessOrIoError = true;
            return false;
        }

        if (!PInvoke.GetFileInformationByHandle(candidate, out BY_HANDLE_FILE_INFORMATION info))
        {
            candidate.Dispose();
            isAccessOrIoError = true;
            return false;
        }

        bool isReparse = (info.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        bool isDirectory = (info.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY) != 0;
        if (isReparse || isDirectory)
        {
            candidate.Dispose();
            isAccessOrIoError = true;
            return false;
        }

        handle = candidate;
        return true;
    }

    public static bool IsWin32AccessDenied(int win32Error) =>
        (WIN32_ERROR)win32Error is WIN32_ERROR.ERROR_ACCESS_DENIED or WIN32_ERROR.ERROR_SHARING_VIOLATION;

    public static int GetLastError() => Marshal.GetLastWin32Error();
}
