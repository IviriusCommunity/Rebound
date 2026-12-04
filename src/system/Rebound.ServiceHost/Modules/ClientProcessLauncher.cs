// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32.SafeHandles;
using Rebound.Core.IPC;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Rebound.ServiceHost.Modules;

/// <summary>
/// Runs a legacy app with the connected process's primary token. Neither a path
/// allowlist nor a matching user SID authorizes use of the service's elevated token.
/// </summary>
internal static partial class ClientProcessLauncher
{
    internal static unsafe void Start(PipeConnection connection, LegacyLaunchRequest request)
    {
        using var clientToken = connection.OpenClientToken();
        // TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT |
        // TOKEN_ADJUST_SESSIONID, SecurityImpersonation, TokenPrimary. The Windows
        // process creation path needs both adjustment rights on this duplicate;
        // real elevated-host tests fail with access denied if either is omitted.
        if (!DuplicateTokenEx(clientToken, 0x018B, 0, 2, 1, out var primaryToken))
        {
            int error = Marshal.GetLastPInvokeError();
            primaryToken.Dispose();
            throw new Win32Exception(error);
        }

        using (primaryToken)
        {
            if (!CreateEnvironmentBlock(out nint environment, primaryToken, false))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            try
            {
                // Explicit application path and quoting avoid executable search ambiguity.
                char[] commandLine = ($"\"{request.ExecutablePath}\" {request.Arguments}\0").ToCharArray();
                var startup = new StartupInfo { Size = (uint)sizeof(StartupInfo) };
                fixed (char* command = commandLine)
                {
                    if (!CreateProcessWithTokenW(primaryToken, 0, request.ExecutablePath,
                        command, 0x00000400, environment,
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        ref startup, out var process))
                        throw new Win32Exception(Marshal.GetLastPInvokeError());

                    CloseHandle(process.Thread);
                    CloseHandle(process.Process);
                }
            }
            finally
            {
                DestroyEnvironmentBlock(environment);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize;
        public nint ReservedData, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access,
        nint attributes, int impersonationLevel, int tokenType, out SafeAccessTokenHandle duplicate);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessWithTokenW(SafeAccessTokenHandle token,
        uint logonFlags, string application, char* commandLine, uint flags, nint environment,
        string directory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(out nint environment,
        SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(nint environment);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
