using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;

internal sealed class TargetProcess : IAsyncDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    internal Process Process { get; }

    private TargetProcess(Process process, NamedPipeServerStream pipe)
    {
        Process = process;
        _pipe = pipe;
        _reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
    }

    internal static async Task<TargetProcess> StartAsync(string executable, bool standard = false)
    {
        string name = "Rebound.Injection.Tests." + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 4096, 4096, security);
        Process? process = null;
        try
        {
            if (standard)
            {
                using var token = TestTokens.StandardUserToken();
                process = TestTokens.StartWithToken(token, executable, name);
            }
            else
            {
                process = Process.Start(new ProcessStartInfo(executable, name)
                { UseShellExecute = false, CreateNoWindow = true })!;
            }
            var connection = pipe.WaitForConnectionAsync();
            var exited = process.WaitForExitAsync();
            if (await Task.WhenAny(connection, exited).WaitAsync(TimeSpan.FromSeconds(15)) == exited && !pipe.IsConnected)
                throw new Exception($"Native peer exited before connecting: {process.ExitCode}.");
            await connection;
            var result = new TargetProcess(process, pipe);
            if (await result.CommandAsync("ping") != "ok") throw new Exception("Native peer handshake failed.");
            return result;
        }
        catch
        {
            if (process is not null) { if (!process.HasExited) process.Kill(); process.Dispose(); }
            pipe.Dispose();
            throw;
        }
    }

    internal async Task<string> CommandAsync(string command, int timeoutSeconds = 15)
    {
        await _writer.WriteLineAsync(command);
        return await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(timeoutSeconds))
            ?? throw new Exception("Native peer disconnected.");
    }

    internal async Task ExitAsync()
    {
        if (Process.HasExited) return;
        await _writer.WriteLineAsync("exit");
        await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    public async ValueTask DisposeAsync()
    {
        try { await ExitAsync(); }
        catch { if (!Process.HasExited) Process.Kill(); }
        _writer.Dispose(); _reader.Dispose(); _pipe.Dispose(); Process.Dispose();
    }
}
