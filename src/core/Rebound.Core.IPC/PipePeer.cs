// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Rebound.Core.IPC;

internal static partial class PipePeer
{
    internal const uint TokenQuery = 0x0008;
    internal const uint TokenDuplicate = 0x0002;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char* path, ref uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(SafeAccessTokenHandle token,
        int informationClass, void* information, uint length, out uint required);

    internal static unsafe uint GetTokenValue(SafeAccessTokenHandle token, int informationClass)
    {
        uint value;
        if (!GetTokenInformation(token, informationClass, &value, sizeof(uint), out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return value;
    }

    internal static unsafe string GetIntegrityLevel(SafeAccessTokenHandle token)
    {
        // TOKEN_MANDATORY_LABEL contains a SID_AND_ATTRIBUTES at offset zero.
        GetTokenInformation(token, 25, null, 0, out uint required);
        var data = new byte[checked((int)required)];
        fixed (byte* buffer = data)
        {
            if (!GetTokenInformation(token, 25, buffer, required, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new SecurityIdentifier(*(nint*)buffer).Value;
        }
    }

    internal static unsafe string GetPrivileges(SafeAccessTokenHandle token) =>
        ReadTokenData(token, 3, data =>
        {
            byte* buffer = (byte*)data;
            uint count = *(uint*)buffer;
            var entries = new List<string>();
            for (uint i = 0; i < count; i++)
            {
                byte* privilege = buffer + 4 + i * 12;
                // USED_FOR_ACCESS is audit state, not an authorization difference.
                uint attributes = *(uint*)(privilege + 8) & 0x7FFFFFFF;
                entries.Add($"{*(uint*)privilege:X8}{*(uint*)(privilege + 4):X8}:{attributes:X8}");
            }
            entries.Sort(StringComparer.Ordinal);
            return string.Join('|', entries);
        });

    internal static unsafe string GetGroups(SafeAccessTokenHandle token, int informationClass) =>
        ReadTokenData(token, informationClass, data =>
        {
            byte* buffer = (byte*)data;
            uint count = *(uint*)buffer;
            int offset = IntPtr.Size; // DWORD count followed by pointer-aligned SID_AND_ATTRIBUTES.
            int stride = IntPtr.Size == 8 ? 16 : 8;
            var entries = new List<string>();
            for (uint i = 0; i < count; i++)
            {
                byte* group = buffer + offset + i * stride;
                string sid = new SecurityIdentifier(*(nint*)group).Value;
                uint attributes = *(uint*)(group + IntPtr.Size);
                entries.Add($"{sid}:{attributes:X8}");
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

    internal static unsafe ulong GetAuthenticationId(SafeAccessTokenHandle token)
    {
        // TOKEN_STATISTICS starts with TokenId and AuthenticationId (two LUIDs).
        byte* data = stackalloc byte[256];
        if (!GetTokenInformation(token, 10, data, 256, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return *(ulong*)(data + 8);
    }

    internal static SafeAccessTokenHandle OpenToken(SafeProcessHandle process, uint access)
    {
        if (!OpenProcessToken(process, access, out var token))
        {
            int error = Marshal.GetLastPInvokeError();
            token.Dispose();
            throw new Win32Exception(error);
        }
        return token;
    }
}
