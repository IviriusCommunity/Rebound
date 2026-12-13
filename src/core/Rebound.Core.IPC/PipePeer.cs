// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Windows.Win32;
using Windows.Win32.Security;

namespace Rebound.Core.IPC;

internal static class PipePeer
{
    internal const uint TokenQuery = 0x0008;
    internal const uint TokenDuplicate = 0x0002;

    private static unsafe bool GetTokenInformation(SafeAccessTokenHandle token,
        int informationClass, void* information, uint length, out uint required) =>
        PInvoke.GetTokenInformation(token, (TOKEN_INFORMATION_CLASS)informationClass, information, length, out required);

    internal static unsafe uint GetTokenValue(SafeAccessTokenHandle token, int informationClass)
    {
        uint value;
        if (!GetTokenInformation(token, informationClass, &value, sizeof(uint), out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return value;
    }

    internal static unsafe string GetIntegrityLevel(SafeAccessTokenHandle token)
    {
        GetTokenInformation(token, 25, null, 0, out uint required);
        var data = new byte[checked((int)required)];
        fixed (byte* buffer = data)
        {
            if (!GetTokenInformation(token, 25, buffer, required, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new SecurityIdentifier((nint)((TOKEN_MANDATORY_LABEL*)buffer)->Label.Sid.Value).Value;
        }
    }

    internal static unsafe string GetPrivileges(SafeAccessTokenHandle token) =>
        ReadTokenData(token, 3, data =>
        {
            var privileges = (TOKEN_PRIVILEGES*)data;
            var entries = new List<string>();
            foreach (var privilege in privileges->Privileges.AsSpan(checked((int)privileges->PrivilegeCount)))
            {
                // USED_FOR_ACCESS is audit state, not an authorization difference.
                uint attributes = (uint)privilege.Attributes & 0x7FFFFFFF;
                entries.Add($"{privilege.Luid.LowPart:X8}{(uint)privilege.Luid.HighPart:X8}:{attributes:X8}");
            }
            entries.Sort(StringComparer.Ordinal);
            return string.Join('|', entries);
        });

    internal static unsafe string GetGroups(SafeAccessTokenHandle token, int informationClass) =>
        ReadTokenData(token, informationClass, data =>
        {
            var groups = (TOKEN_GROUPS*)data;
            var entries = new List<string>();
            foreach (var group in groups->Groups.AsSpan(checked((int)groups->GroupCount)))
            {
                string sid = new SecurityIdentifier((nint)group.Sid.Value).Value;
                entries.Add($"{sid}:{group.Attributes:X8}");
            }
            entries.Sort(StringComparer.Ordinal);
            return string.Join('|', entries);
        });

    private static unsafe string ReadTokenData(SafeAccessTokenHandle token, int informationClass, Func<nint, string> read)
    {
        GetTokenInformation(token, informationClass, null, 0, out uint required);
        var data = new byte[checked((int)required)];
        fixed (byte* buffer = data)
        {
            if (!GetTokenInformation(token, informationClass, buffer, required, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            // SID pointers in the returned structures are valid only while pinned.
            return read((nint)buffer);
        }
    }

    internal static unsafe string GetAppContainerSid(SafeAccessTokenHandle token) =>
        ReadTokenData(token, 31, data =>
        {
            nint sidPtr = *(nint*)data;
            return sidPtr == 0 ? string.Empty : new SecurityIdentifier(sidPtr).Value;
        });

    internal static unsafe ulong GetAuthenticationId(SafeAccessTokenHandle token)
    {
        TOKEN_STATISTICS data;
        if (!GetTokenInformation(token, 10, &data, (uint)sizeof(TOKEN_STATISTICS), out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return ((ulong)(uint)data.AuthenticationId.HighPart << 32) | data.AuthenticationId.LowPart;
    }

    internal static SafeAccessTokenHandle OpenToken(SafeHandle process, uint access)
    {
        if (!PInvoke.OpenProcessToken(process, (TOKEN_ACCESS_MASK)access, out var token))
        {
            int error = Marshal.GetLastPInvokeError();
            token.Dispose();
            throw new Win32Exception(error);
        }
        // CsWin32 returns SafeFileHandle; WindowsIdentity requires SafeAccessTokenHandle.
        using (token)
        {
            var result = new SafeAccessTokenHandle(token.DangerousGetHandle());
            token.SetHandleAsInvalid();
            return result;
        }
    }
}
