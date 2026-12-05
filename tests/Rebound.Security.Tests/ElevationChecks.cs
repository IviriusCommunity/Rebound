using Rebound.Core.IPC;
using Rebound.ServiceHost.Modules;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

internal sealed record TokenReport(bool Administrator, string Integrity, string UserSid, int ProcessId, int SessionId)
{
    internal static TokenReport Current()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        using var process = Process.GetCurrentProcess();
        return new(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
            TestTokens.Integrity(identity.AccessToken), identity.User!.Value, Environment.ProcessId, process.SessionId);
    }

    internal void Save(string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path);
    }
}

internal static class ElevationChecks
{
    internal static async Task RunStandardSuiteAsync(string outputDirectory)
    {
        outputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outputDirectory);
        string log = Path.Combine(outputDirectory, "standard-suite.log");
        using var standardToken = TestTokens.StandardUserToken();
        using var process = TestTokens.StartWithToken(standardToken, Environment.ProcessPath!, $"--suite-log \"{log}\"");
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            var identity = JsonSerializer.Deserialize<TokenReport>(await File.ReadAllTextAsync(log + ".token.json"))!;
            string output = await File.ReadAllTextAsync(log);
            if (process.ExitCode != 0 || identity.Administrator || identity.Integrity != "S-1-16-8192" ||
                !output.Contains(" checks passed. Windows IPC integration;", StringComparison.Ordinal))
                throw new InvalidOperationException($"Standard-user regression failed. Exit={process.ExitCode}. See {log}");
            Console.WriteLine("PASS standard-user suite: all checks passed, administrator=false, integrity=medium");
            Console.WriteLine($"Standard-user evidence: {outputDirectory}");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    internal static async Task PeerAsync(string pipeName, string reportPrefix)
    {
        TokenReport.Current().Save(reportPrefix + ".peer.json");
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await pipe.ConnectAsync(timeout.Token);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes("LAUNCH_REPORT\n"), timeout.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        string? response = await reader.ReadLineAsync(timeout.Token);
        if (response != "LAUNCHED")
            throw new InvalidOperationException($"Elevated host rejected report launch: {response}");
    }

    internal static async Task RunAsync(string outputDirectory, Action<bool, string> check)
    {
        Directory.CreateDirectory(outputDirectory);
        TokenReport hostState = TokenReport.Current();
        hostState.Save(Path.Combine(outputDirectory, "host.json"));
        check(hostState.Administrator && hostState.Integrity == "S-1-16-12288", "elevated launch host has high integrity");

        foreach (bool elevatedPeer in new[] { false, true })
        {
            string scenario = elevatedPeer ? "elevated-client" : "standard-client";
            string prefix = Path.Combine(outputDirectory, scenario);
            string reportPath = prefix + ".child.json";
            string pipeName = $"Rebound.Elevation.Tests.{Guid.NewGuid():N}";
            using var host = new PipeHost(pipeName, AccessLevel.Everyone);
            var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.MessageReceived += (sender, e) =>
            {
                var connection = (PipeConnection)sender!;
                try
                {
                    if (e.Message != "LAUNCH_REPORT") throw new InvalidOperationException("Unexpected test request.");
                    // Only the test runner constructs this diagnostic request. The
                    // production parser's allowlist is exercised by the base suite.
                    ClientProcessLauncher.Start(connection,
                        new LegacyLaunchRequest(Environment.ProcessPath!, $"--token-report \"{reportPath}\""));
                    connection.WriteMessage("LAUNCHED");
                    launched.TrySetResult();
                }
                catch (Exception ex)
                {
                    launched.TrySetException(ex);
                    connection.WriteMessage($"ERROR:{ex.GetType().Name}:{ex.Message}");
                }
            };
            Task loop = host.StartAsync();
            Process? peer = null;
            try
            {
                string arguments = $"--elevation-peer {pipeName} \"{prefix}\"";
                if (elevatedPeer)
                {
                    peer = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, arguments)
                    {
                        UseShellExecute = false, CreateNoWindow = true
                    })!;
                }
                else
                {
                    using var linked = TestTokens.StandardUserToken();
                    using var identity = new WindowsIdentity(linked.DangerousGetHandle());
                    check(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) &&
                        TestTokens.Integrity(linked) == "S-1-16-8192", "standard peer uses the same user's actual medium-integrity Explorer token");
                    peer = TestTokens.StartWithToken(linked, Environment.ProcessPath!, arguments);
                }

                await launched.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await peer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                check(peer.ExitCode == 0, $"{scenario} connected and received a successful launch result");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!File.Exists(reportPath)) await Task.Delay(50, timeout.Token);
                TokenReport source = JsonSerializer.Deserialize<TokenReport>(await File.ReadAllTextAsync(prefix + ".peer.json"))!;
                TokenReport child = JsonSerializer.Deserialize<TokenReport>(await File.ReadAllTextAsync(reportPath))!;
                check(source.Administrator == elevatedPeer, $"{scenario} source elevation verified independently");
                check(child.Administrator == source.Administrator && child.Integrity == source.Integrity,
                    $"{scenario} launched child preserves elevation and integrity");
                check(child.UserSid == source.UserSid && child.SessionId == source.SessionId,
                    $"{scenario} launched child preserves user and session");
                check(child.ProcessId != source.ProcessId && child.ProcessId != hostState.ProcessId,
                    $"{scenario} report came from a newly created process");
            }
            finally
            {
                if (peer is not null)
                {
                    if (!peer.HasExited) peer.Kill();
                    peer.Dispose();
                }
                host.StopHost();
                await loop.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Console.WriteLine($"Elevated launch evidence: {outputDirectory}");
    }
}
