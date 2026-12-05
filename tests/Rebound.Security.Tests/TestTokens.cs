using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Principal;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;

internal static class TestTokens
{
    internal static SafeAccessTokenHandle StandardUserToken()
    {
        using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        using var caller = Process.GetCurrentProcess();
        foreach (var candidate in Process.GetProcessesByName("explorer"))
        {
            using (candidate)
            {
                if (candidate.SessionId != caller.SessionId) continue;
                if (!PInvoke.OpenProcessToken(candidate.SafeHandle,
                    TOKEN_ACCESS_MASK.TOKEN_QUERY | TOKEN_ACCESS_MASK.TOKEN_DUPLICATE, out var token))
                {
                    token.Dispose();
                    continue;
                }
                using (token)
                using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                {
                    if (identity.User == current.User && Integrity(token) == "S-1-16-8192" &&
                        !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                        return TransferToken(token);
                }
            }
        }
        throw new InvalidOperationException("No standard Explorer token for the current user and session.");
    }

    internal static unsafe string Integrity(SafeHandle token)
    {
        byte* data = stackalloc byte[512];
        if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, data, 512, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new SecurityIdentifier((nint)((TOKEN_MANDATORY_LABEL*)data)->Label.Sid.Value).Value;
    }

    internal static unsafe Process StartWithToken(SafeAccessTokenHandle token, string executable, string arguments)
    {
        const TOKEN_ACCESS_MASK access = TOKEN_ACCESS_MASK.TOKEN_ASSIGN_PRIMARY |
            TOKEN_ACCESS_MASK.TOKEN_DUPLICATE | TOKEN_ACCESS_MASK.TOKEN_QUERY |
            TOKEN_ACCESS_MASK.TOKEN_ADJUST_DEFAULT | TOKEN_ACCESS_MASK.TOKEN_ADJUST_SESSIONID;
        if (!PInvoke.DuplicateTokenEx(token, access, null, SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation,
            TOKEN_TYPE.TokenPrimary, out var primary))
        {
            int error = Marshal.GetLastPInvokeError();
            primary.Dispose();
            throw new Win32Exception(error);
        }
        using var primaryLifetime = primary;
        char[] commandLine = ($"\"{executable}\" {arguments}\0").ToCharArray();
        var startup = new STARTUPINFOW { cb = (uint)sizeof(STARTUPINFOW) };
        if (!PInvoke.CreateEnvironmentBlock(out void* environment, primary, false))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            fixed (char* command = commandLine)
            fixed (char* application = executable)
            fixed (char* directory = Environment.GetFolderPath(Environment.SpecialFolder.System))
            {
                PROCESS_INFORMATION information;
                // A hidden console peer, never a persistent elevated command broker.
                if (!PInvoke.CreateProcessWithToken((HANDLE)primary.DangerousGetHandle(), 0, application, command,
                    PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW | PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT,
                    environment, directory, &startup, &information))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                try
                {
                    var process = Process.GetProcessById((int)information.dwProcessId);
                    _ = process.SafeHandle;
                    return process;
                }
                finally
                {
                    PInvoke.CloseHandle(information.hThread);
                    PInvoke.CloseHandle(information.hProcess);
                }
            }
        }
        finally { PInvoke.DestroyEnvironmentBlock(environment); }
    }

    internal static SafeAccessTokenHandle Restrict(SafeAccessTokenHandle token)
    {
        if (!PInvoke.CreateRestrictedToken(token, CREATE_RESTRICTED_TOKEN_FLAGS.DISABLE_MAX_PRIVILEGE,
            [], [], [], out var restricted))
        {
            int error = Marshal.GetLastPInvokeError();
            restricted.Dispose();
            throw new Win32Exception(error);
        }
        using (restricted) return TransferToken(restricted);
    }

    // WindowsIdentity.RunImpersonated requires this BCL handle type.
    private static SafeAccessTokenHandle TransferToken(SafeFileHandle token)
    {
        var result = new SafeAccessTokenHandle(token.DangerousGetHandle());
        token.SetHandleAsInvalid();
        return result;
    }
}
