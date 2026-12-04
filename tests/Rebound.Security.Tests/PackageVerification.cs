using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.IO.Pipes;
using System.Text;
using TerraFX.Interop.Windows;

internal static partial class PackageVerification
{
    internal static async Task RequestMsconfigAsync(string reportPath)
    {
        var existing = Process.GetProcessesByName("msconfig").Select(p => { using (p) return p.Id; }).ToHashSet();
        var source = TokenReport.Current();
        using var pipe = new NamedPipeClientStream(".", "REBOUND_LAUNCHER", PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await pipe.ConnectAsync(timeout.Token);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        Rebound.Core.IPC.LegacyLaunchRequest.TryCreate("msconfig.exe", string.Empty, out var request);
        var requestId = Guid.NewGuid();
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(Rebound.Core.IPC.LegacyLaunchProtocol.EncodeRequest(requestId, request!) + "\n"), timeout.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        string? response = await reader.ReadLineAsync(timeout.Token);
        if (response is null || !Rebound.Core.IPC.LegacyLaunchProtocol.TryParseResponse(response, out var result) || result.RequestId != requestId)
            throw new InvalidOperationException("ServiceHost did not acknowledge the actual launch request.");
        // Keep the requesting process and endpoint alive while the actual service
        // handles its request; no test stub handles this production pipe.
        await Task.Delay(2500);
        var children = Process.GetProcessesByName("msconfig")
            .Select(p => { using (p) return p.Id; }).Where(id => !existing.Contains(id)).Select(Inspect).ToArray();
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new { Sender = source, ServerProcessId = server, Result = result, Children = children },
            new JsonSerializerOptions { WriteIndented = true }));
    }

    internal static async Task ProbeStandardMsconfigAsync(string reportPath)
    {
        using var token = TestTokens.StandardUserToken();
        using var helper = TestTokens.StartWithToken(token, Environment.ProcessPath!, $"--request-msconfig \"{Path.GetFullPath(reportPath)}\"");
        await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if (helper.ExitCode != 0) throw new InvalidOperationException($"Standard msconfig probe failed: {helper.ExitCode}");
        Console.WriteLine(await File.ReadAllTextAsync(reportPath));
    }

    internal static unsafe void Activate(string family, string arguments, string? reportPath = null)
    {
        int initialized = TerraFX.Interop.Windows.Windows.CoInitializeEx(null, (uint)COINIT.COINIT_MULTITHREADED);
        Marshal.ThrowExceptionForHR(initialized);
        IApplicationActivationManager* manager = null;
        try
        {
            var clsid = CLSID.CLSID_ApplicationActivationManager;
            var iid = IID.IID_IApplicationActivationManager;
            int result = TerraFX.Interop.Windows.Windows.CoCreateInstance(&clsid, null,
                (uint)CLSCTX.CLSCTX_INPROC_SERVER, &iid, (void**)&manager);
            Marshal.ThrowExceptionForHR(result);
            string identifier = family + "!App";
            uint processId;
            fixed (char* name = identifier)
            fixed (char* input = arguments)
            {
                result = manager->ActivateApplication(name, input, ACTIVATEOPTIONS.AO_NONE, &processId);
            }
            Marshal.ThrowExceptionForHR(result);
            string report = JsonSerializer.Serialize(Inspect((int)processId), new JsonSerializerOptions { WriteIndented = true });
            if (reportPath is not null) File.WriteAllText(reportPath, report);
            else Console.WriteLine(report);
        }
        finally
        {
            if (manager is not null) manager->Release();
            TerraFX.Interop.Windows.Windows.CoUninitialize();
        }
    }

    internal static async Task ActivateStandardAsync(string family, string reportPath, string arguments)
    {
        using var token = TestTokens.StandardUserToken();
        string encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(arguments));
        using var helper = TestTokens.StartWithToken(token, Environment.ProcessPath!,
            $"--activate-package-report {family} \"{encoded}\" \"{Path.GetFullPath(reportPath)}\"");
        await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        if (helper.ExitCode != 0)
            throw new InvalidOperationException($"Standard package activation failed: exit {helper.ExitCode}.");
        Console.WriteLine(await File.ReadAllTextAsync(reportPath));
    }

    internal static object Inspect(int processId)
    {
        using var process = Process.GetProcessById(processId);
        if (!OpenProcessToken(process.SafeHandle, 0x000A, out var token))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            return new
            {
                ProcessId = processId,
                Executable = process.MainModule?.FileName,
                PackageFamily = Family(process.SafeHandle),
                Administrator = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
                Integrity = TestTokens.Integrity(token),
                SessionId = process.SessionId,
                UserSid = identity.User!.Value
            };
        }
    }

    internal static void LaunchStandard(string executable, string arguments)
    {
        using var token = TestTokens.StandardUserToken();
        using var process = TestTokens.StartWithToken(token, Path.GetFullPath(executable), arguments);
        Console.WriteLine(JsonSerializer.Serialize(Inspect(process.Id), new JsonSerializerOptions { WriteIndented = true }));
    }

    private static unsafe string? Family(SafeProcessHandle process)
    {
        var buffer = new char[512];
        uint length = (uint)buffer.Length;
        fixed (char* value = buffer)
        {
            int result = GetPackageFamilyName(process, ref length, value);
            if (result == 15700) return null; // APPMODEL_ERROR_NO_PACKAGE.
            if (result != 0) throw new Win32Exception(result);
            return new string(value, 0, (int)length - 1);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetPackageFamilyName(SafeProcessHandle process, ref uint length, char* name);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
