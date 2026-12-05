// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32.SafeHandles;
using Rebound.Core.IPC;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;

namespace Rebound.ServiceHost.Modules;

/// <summary>Runs a legacy app with the verified client token, never the host token.</summary>
internal static class ClientProcessLauncher
{
    internal static unsafe void Start(PipeConnection connection, LegacyLaunchRequest request)
    {
        using var clientToken = connection.OpenClientToken();
        // Both adjustment rights are required by the Windows process creation path.
        const TOKEN_ACCESS_MASK access = TOKEN_ACCESS_MASK.TOKEN_ASSIGN_PRIMARY |
            TOKEN_ACCESS_MASK.TOKEN_DUPLICATE | TOKEN_ACCESS_MASK.TOKEN_QUERY |
            TOKEN_ACCESS_MASK.TOKEN_ADJUST_DEFAULT | TOKEN_ACCESS_MASK.TOKEN_ADJUST_SESSIONID;
        HANDLE primary;
        if (!PInvoke.DuplicateTokenEx((HANDLE)clientToken.DangerousGetHandle(), access, null,
            SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation, TOKEN_TYPE.TokenPrimary, &primary))
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        using var primaryToken = new SafeAccessTokenHandle((nint)primary.Value);
        void* environment;
        if (!PInvoke.CreateEnvironmentBlock(&environment, primary, false))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            char[] commandLine = ($"\"{request.ExecutablePath}\" {request.Arguments}\0").ToCharArray();
            var startup = new STARTUPINFOW { cb = (uint)sizeof(STARTUPINFOW) };
            PROCESS_INFORMATION process;
            fixed (char* command = commandLine)
            fixed (char* application = request.ExecutablePath)
            fixed (char* directory = Environment.GetFolderPath(Environment.SpecialFolder.System))
            {
                if (!PInvoke.CreateProcessWithToken(primary, 0, application, command,
                    PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT, environment,
                    directory, &startup, &process))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                PInvoke.CloseHandle(process.hThread);
                PInvoke.CloseHandle(process.hProcess);
            }
        }
        finally { PInvoke.DestroyEnvironmentBlock(environment); }
    }
}
