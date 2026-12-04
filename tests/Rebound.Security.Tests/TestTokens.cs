using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Principal;

internal static partial class TestTokens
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
                if (!OpenProcessToken(candidate.SafeHandle, 0x000A, out var token))
                {
                    token.Dispose();
                    continue;
                }
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                if (identity.User == current.User && Integrity(token) == "S-1-16-8192" &&
                    !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    return token;
                token.Dispose();
            }
        }
        throw new InvalidOperationException("No standard Explorer token for the current user and session.");
    }

    internal static unsafe string Integrity(SafeAccessTokenHandle token)
    {
        byte* data = stackalloc byte[512];
        if (!GetTokenInformationBuffer(token, 25, data, 512, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new SecurityIdentifier(*(nint*)data).Value;
    }

    internal static unsafe Process StartWithToken(SafeAccessTokenHandle token, string executable, string arguments)
    {
        if (!DuplicateTokenEx(token, 0x018B, 0, 2, 1, out var primary))
        {
            int error = Marshal.GetLastPInvokeError();
            primary.Dispose();
            throw new Win32Exception(error);
        }
        using var primaryLifetime = primary;
        char[] commandLine = ($"\"{executable}\" {arguments}\0").ToCharArray();
        var startup = new StartupInfo { Size = (uint)sizeof(StartupInfo) };
        if (!CreateEnvironmentBlock(out nint environment, primary, false))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            fixed (char* command = commandLine)
            {
                // A hidden console peer, never a persistent elevated command broker.
                if (!CreateProcessWithTokenW(primary, 0, executable, command, 0x08000400,
                    environment, Environment.GetFolderPath(Environment.SpecialFolder.System), ref startup, out var information))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                try
                {
                    var process = Process.GetProcessById((int)information.ProcessId);
                    _ = process.SafeHandle;
                    return process;
                }
                finally
                {
                    CloseHandle(information.Thread);
                    CloseHandle(information.Process);
                }
            }
        }
        finally { DestroyEnvironmentBlock(environment); }
    }

    internal static SafeAccessTokenHandle Restrict(SafeAccessTokenHandle token)
    {
        if (!CreateRestrictedToken(token, 1, 0, 0, 0, 0, 0, 0, out var restricted))
        {
            int error = Marshal.GetLastPInvokeError();
            restricted.Dispose();
            throw new Win32Exception(error);
        }
        return restricted;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags,
        uint disableCount, nint disabledSids, uint deleteCount, nint deletedPrivileges,
        uint restrictedCount, nint restrictedSids, out SafeAccessTokenHandle restricted);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access,
        nint attributes, int impersonationLevel, int tokenType, out SafeAccessTokenHandle duplicate);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformationBuffer(SafeAccessTokenHandle token,
        int informationClass, void* information, uint length, out uint required);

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
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessWithTokenW(SafeAccessTokenHandle token,
        uint logonFlags, string application, char* commandLine, uint flags, nint environment,
        string directory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(out nint environment,
        SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(nint environment);
}
