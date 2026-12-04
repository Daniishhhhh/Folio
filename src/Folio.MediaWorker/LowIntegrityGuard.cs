using System;
using System.Runtime.InteropServices;
using Folio.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace Folio.MediaWorker;

public enum LowIntegrityResult
{
    Applied,
    AlreadyLow,
    Failed
}

/// <summary>
/// Lowers the worker process token Mandatory Integrity Level to Low (<c>0x1000</c>)
/// and strips dangerous token privileges at startup (Architecture.md §8, Task 3.6).
/// </summary>
public static unsafe class LowIntegrityGuard
{
    public const uint SecurityMandatoryLowRid = 0x00001000u;
    private const uint SeGroupIntegrity = 0x00000020u;
    private const uint SecurityMaxSidSize = 68u;

    private static readonly string[] PrivilegesToRemove =
    [
        "SeDebugPrivilege",
        "SeTakeOwnershipPrivilege",
        "SeLoadDriverPrivilege",
        "SeSystemEnvironmentPrivilege",
        "SeImpersonatePrivilege",
        "SeCreateTokenPrivilege",
        "SeTcbPrivilege",
    ];

    public static LowIntegrityResult Apply(IRedactedLogger? logger = null)
    {
        HANDLE tokenHandle = HANDLE.Null;
        try
        {
            const TOKEN_ACCESS_MASK access =
                TOKEN_ACCESS_MASK.TOKEN_ADJUST_DEFAULT |
                TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES |
                TOKEN_ACCESS_MASK.TOKEN_QUERY;

            if (!PInvoke.OpenProcessToken(PInvoke.GetCurrentProcess(), access, &tokenHandle))
            {
                int openErr = Marshal.GetLastPInvokeError();
                LogFailure(logger, openErr);
                return LowIntegrityResult.Failed;
            }

            if (TryGetCurrentIntegrityRid(tokenHandle, out uint currentRid) && currentRid <= SecurityMandatoryLowRid)
            {
                RemovePrivileges(tokenHandle);
                logger?.LogSafeDebug("Low IL already active.");
                return LowIntegrityResult.AlreadyLow;
            }

            if (!TrySetLowIntegritySid(tokenHandle, out int setError))
            {
                LogFailure(logger, setError);
                return LowIntegrityResult.Failed;
            }

            RemovePrivileges(tokenHandle);
            logger?.LogSafeDebug("Low IL applied.");
            return LowIntegrityResult.Applied;
        }
        finally
        {
            if (!tokenHandle.IsNull)
            {
                PInvoke.CloseHandle(tokenHandle);
            }
        }
    }

    internal static bool TryGetCurrentIntegrityRid(HANDLE tokenHandle, out uint rid)
    {
        rid = 0;
        byte[] buffer = new byte[128];
        uint requiredLength = 0;

        fixed (byte* pBuf = buffer)
        {
            if (!PInvoke.GetTokenInformation(
                tokenHandle,
                TOKEN_INFORMATION_CLASS.TokenIntegrityLevel,
                pBuf,
                (uint)buffer.Length,
                &requiredLength))
            {
                if (requiredLength > buffer.Length && requiredLength <= 4096)
                {
                    buffer = new byte[requiredLength];
                    fixed (byte* pResized = buffer)
                    {
                        if (!PInvoke.GetTokenInformation(
                            tokenHandle,
                            TOKEN_INFORMATION_CLASS.TokenIntegrityLevel,
                            pResized,
                            (uint)buffer.Length,
                            &requiredLength))
                        {
                            return false;
                        }

                        return TryExtractRidFromLabel((TOKEN_MANDATORY_LABEL*)pResized, out rid);
                    }
                }

                return false;
            }

            return TryExtractRidFromLabel((TOKEN_MANDATORY_LABEL*)pBuf, out rid);
        }
    }

    private static bool TryExtractRidFromLabel(TOKEN_MANDATORY_LABEL* label, out uint rid)
    {
        rid = 0;
        if (label is null)
        {
            return false;
        }

        PSID sid = label->Label.Sid;
        byte* countPtr = PInvoke.GetSidSubAuthorityCount(sid);
        if (countPtr is null || *countPtr == 0)
        {
            return false;
        }

        uint* ridPtr = PInvoke.GetSidSubAuthority(sid, (uint)(*countPtr - 1));
        if (ridPtr is null)
        {
            return false;
        }

        rid = *ridPtr;
        return true;
    }

    private static bool TrySetLowIntegritySid(HANDLE tokenHandle, out int errorCode)
    {
        errorCode = 0;
        Span<byte> sidBytes = stackalloc byte[(int)SecurityMaxSidSize];
        uint sidSize = SecurityMaxSidSize;

        fixed (byte* pSid = sidBytes)
        {
            if (!PInvoke.CreateWellKnownSid(
                WELL_KNOWN_SID_TYPE.WinLowLabelSid,
                PSID.Null,
                (PSID)pSid,
                &sidSize))
            {
                errorCode = Marshal.GetLastPInvokeError();
                return false;
            }
        }

        int labelHeaderSize = sizeof(TOKEN_MANDATORY_LABEL);
        byte[] payload = new byte[labelHeaderSize + (int)sidSize];
        fixed (byte* pPayload = payload)
        {
            byte* pTargetSid = pPayload + labelHeaderSize;
            sidBytes[..(int)sidSize].CopyTo(new Span<byte>(pTargetSid, (int)sidSize));

            TOKEN_MANDATORY_LABEL* mandatoryLabel = (TOKEN_MANDATORY_LABEL*)pPayload;
            mandatoryLabel->Label = new SID_AND_ATTRIBUTES
            {
                Sid = (PSID)pTargetSid,
                Attributes = SeGroupIntegrity,
            };

            if (!PInvoke.SetTokenInformation(
                tokenHandle,
                TOKEN_INFORMATION_CLASS.TokenIntegrityLevel,
                pPayload,
                (uint)payload.Length))
            {
                errorCode = Marshal.GetLastPInvokeError();
                return false;
            }
        }

        return true;
    }

    private static void RemovePrivileges(HANDLE tokenHandle)
    {
        foreach (string privilegeName in PrivilegesToRemove)
        {
            if (!PInvoke.LookupPrivilegeValue(null, privilegeName, out LUID luid))
            {
                continue;
            }

            TOKEN_PRIVILEGES tokenPrivileges = new()
            {
                PrivilegeCount = 1,
            };
            tokenPrivileges.Privileges[0] = new LUID_AND_ATTRIBUTES
            {
                Luid = luid,
                Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_REMOVED,
            };

            PInvoke.AdjustTokenPrivileges(
                tokenHandle,
                false,
                &tokenPrivileges,
                0,
                null,
                null);
        }
    }

    private static void LogFailure(IRedactedLogger? logger, int win32ErrorCode)
    {
        if (logger is not null)
        {
            logger.LogSafeWarning("Low IL hardening failed: {Win32ErrorCode}.", win32ErrorCode);
        }
        else
        {
            Console.Error.WriteLine($"Low IL hardening failed: {win32ErrorCode}.");
        }
    }
}
