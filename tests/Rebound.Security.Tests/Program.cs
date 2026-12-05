using Rebound.Core.IPC;
using Rebound.ServiceHost.Modules;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

if (args is ["--request-msconfig", string msconfigReport])
{
    await PackageVerification.RequestMsconfigAsync(msconfigReport);
    return;
}
if (args is ["--standard-msconfig", string standardMsconfigReport])
{
    await PackageVerification.ProbeStandardMsconfigAsync(standardMsconfigReport);
    return;
}

if (args.Length is 3 or 4 && args[0] == "--activate-standard-package")
{
    await PackageVerification.ActivateStandardAsync(args[1], args[2], args.Length == 4 ? args[3] : string.Empty);
    return;
}
if (args is ["--activate-package-report", string family, string encodedArguments, string activationReport])
{
    PackageVerification.Activate(family, Encoding.UTF8.GetString(Convert.FromBase64String(encodedArguments)), activationReport);
    return;
}

if (args.Length is 2 or 3 && args[0] == "--activate-package")
{
    PackageVerification.Activate(args[1], args.Length == 3 ? args[2] : string.Empty);
    return;
}

if (args is ["--inspect-process", string inspectedPid])
{
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(PackageVerification.Inspect(int.Parse(inspectedPid)),
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return;
}
if (args.Length is 2 or 3 && args[0] == "--launch-standard")
{
    PackageVerification.LaunchStandard(args[1], args.Length == 3 ? args[2] : string.Empty);
    return;
}

using var suiteLog = args.Length == 2 && args[0] == "--suite-log"
    ? new StreamWriter(args[1]) { AutoFlush = true }
    : null;
if (suiteLog is not null)
{
    Console.SetOut(suiteLog);
    Console.SetError(suiteLog);
    TokenReport.Current().Save(args[1] + ".token.json");
}
if (args is ["--standard-suite", string standardResults])
{
    await ElevationChecks.RunStandardSuiteAsync(standardResults);
    return;
}

if (args is ["--token-report", string reportPath])
{
    TokenReport.Current().Save(reportPath);
    return;
}
if (args is ["--elevation-peer", string elevationPipe, string reportPrefix])
{
    await ElevationChecks.PeerAsync(elevationPipe, reportPrefix);
    return;
}

if (args is ["--client", string pipeName])
{
    Console.WriteLine(await Exchange(pipeName, "hello") ?? "REJECTED");
    return;
}

int passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine($"PASS {description}");
    passed++;
}

await LaunchFeedbackChecks.RunAsync(Check);

string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
Check(LegacyLaunchRequest.TryParse("LAUNCH:winver.exe", out var winver) &&
    winver!.ExecutablePath == Path.Combine(systemDirectory, "winver.exe"), "legacy executable resolves to System32");
Check(LegacyLaunchRequest.TryParse($"LAUNCH:control.exe\\lnbrk\\{Encode("/name Microsoft.System")}", out var control) &&
    control!.Arguments == "/name Microsoft.System", "Control Panel arguments preserved");
Check(LegacyLaunchRequest.TryParse("LAUNCH:admintools", out var tools) &&
    tools!.Arguments == "/name Microsoft.AdministrativeTools", "Windows Tools alias resolves explicitly");
foreach (string invalid in new[]
{
    "LAUNCH:", "LAUNCH:cmd.exe", "LAUNCH:powershell.exe", "LAUNCH:https://example.com",
    "LAUNCH:..\\winver.exe", "LAUNCH:C:\\Temp\\winver.exe", "LAUNCH:\"winver.exe\"",
    "LAUNCH:winver.exe\\lnbrk\\invalid!", $"LAUNCH:winver.exe\\lnbrk\\{Encode("\0")}",
    "LAUNCH:winver.exe\\lnbrk\\/w==", $"LAUNCH:admintools\\lnbrk\\{Encode("extra")}",
    $"LAUNCH:control.exe\\lnbrk\\{Encode(new string('a', 32767))}", "UNKNOWN:winver.exe"
})
    Check(!LegacyLaunchRequest.TryParse(invalid, out _), $"reject malformed/unauthorized launch: {invalid[..Math.Min(invalid.Length, 65)]}");

{
    string name = $"Rebound.Security.Tests.{Guid.NewGuid():N}";
    using var host = new PipeHost(name, AccessLevel.CurrentProcess);
    var received = new System.Collections.Concurrent.ConcurrentBag<string>();
    var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    host.MessageReceived += (_, e) =>
    {
        received.Add(e.Message);
        if (received.Count == 24) complete.TrySetResult();
    };
    Task loop = host.StartAsync();
    try
    {
        using var client = new PipeClient(name);
        await client.ConnectAsync();
        string[] messages = Enumerable.Range(0, 24).Select(i => $"{i}:{new string('x', 512)}").ToArray();
        await Task.WhenAll(messages.Select(client.SendAsync));
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(received.Count == 24, "managed client can send immediately after ConnectAsync");
        Check(received.Order().SequenceEqual(messages.Order()), "concurrent sends arrive complete without interleaving");
    }
    finally
    {
        host.StopHost();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

foreach (var level in new[] { AccessLevel.Everyone, AccessLevel.CurrentProcess, AccessLevel.ModWhitelist, (AccessLevel)99 })
{
    string name = $"Rebound.Security.Tests.{Guid.NewGuid():N}";
    using var host = new PipeHost(name, level);
    host.MessageReceived += (sender, _) => ((PipeConnection)sender!).WriteMessage("ACK");
    Task loop = host.StartAsync();
    try
    {
        string? response = await Exchange(name, "hello");
        Check((response == "ACK") == (level is AccessLevel.Everyone or AccessLevel.CurrentProcess), $"access policy {level}");
        if (level == AccessLevel.ModWhitelist)
        {
            host.WhitelistedPaths.Add(Environment.ProcessPath!.ToUpperInvariant());
            Check(await Exchange(name, "hello") == "ACK", "absolute executable whitelist matches case-insensitively");
            host.WhitelistedPaths.Clear();
            host.WhitelistedPaths.Add(Path.GetFileName(Environment.ProcessPath!));
            Check(await Exchange(name, "hello") is null, "relative whitelist entry rejected");
        }
        if (level == AccessLevel.CurrentProcess)
        {
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                ArgumentList = { "--client", name }, RedirectStandardOutput = true, UseShellExecute = false
            })!;
            string output = await child.StandardOutput.ReadToEndAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(child.ExitCode == 0 && output.Trim() == "REJECTED", "different process rejected by CurrentProcess");
        }
        if (level == AccessLevel.Everyone)
        {
            Check(await Exchange(name, new string('a', 65537)) is null, "oversized message disconnects before dispatch");
            Check(await Exchange(name, "hello") == "ACK", "host accepts legitimate client after rejection");
            var tokenChecked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.MessageReceived += (sender, _) =>
            {
                var connection = (PipeConnection)sender!;
                using var token = connection.OpenClientToken();
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                using var current = WindowsIdentity.GetCurrent();
                tokenChecked.TrySetResult(identity.User == current.User && connection.ProcessId == Environment.ProcessId);
            };
            var launchChecked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var testIdentity = WindowsIdentity.GetCurrent();
            bool elevated = new WindowsPrincipal(testIdentity).IsInRole(WindowsBuiltInRole.Administrator);
            if (!elevated)
            {
                host.MessageReceived += (sender, e) =>
                {
                    if (e.Message != "launch-without-privilege") return;
                    try
                    {
                        ClientProcessLauncher.Start((PipeConnection)sender!, winver!);
                        launchChecked.TrySetResult(false);
                    }
                    catch (System.ComponentModel.Win32Exception ex)
                    {
                        launchChecked.TrySetResult(ex.NativeErrorCode == 1314);
                    }
                };
                await Exchange(name, "launch-without-privilege");
                Check(await launchChecked.Task.WaitAsync(TimeSpan.FromSeconds(5)),
                    "launcher refuses to substitute host token when impersonation privilege is unavailable");
            }
            await Exchange(name, "token");
            Check(await tokenChecked.Task.WaitAsync(TimeSpan.FromSeconds(5)), "client token and PID come from connected peer");
        }
    }
    finally
    {
        host.StopHost();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

{
    string name = $"Rebound.Security.Tests.{Guid.NewGuid():N}";
    using var owner = new NamedPipeServerStream(name, PipeDirection.InOut, 2);
    using var host = new PipeHost(name, AccessLevel.Everyone);
    try
    {
        await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(false, "pre-owned pipe must fail startup");
    }
    catch (UnauthorizedAccessException) { Check(true, "pre-owned pipe rejected"); }
    catch (IOException) { Check(true, "pre-owned pipe rejected"); }
}

{
    string name = $"Rebound.Security.Tests.{Guid.NewGuid():N}";
    using var host = new PipeHost(name, AccessLevel.Everyone);
    var denied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    host.MessageReceived += (sender, _) =>
    {
        try
        {
            using var token = ((PipeConnection)sender!).OpenClientToken();
            denied.TrySetResult(false);
        }
        catch (UnauthorizedAccessException) { denied.TrySetResult(true); }
        ((PipeConnection)sender!).WriteMessage("ACK");
    };
    Task loop = host.StartAsync();
    try
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate);
        using var restricted = TestTokens.Restrict(identity.AccessToken);
        await WindowsIdentity.RunImpersonatedAsync(restricted, () => Exchange(name, "restricted"));
        Check(await denied.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            "restricted pipe caller cannot obtain the more privileged process primary token");
    }
    finally
    {
        host.StopHost();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

if (TokenReport.Current().Administrator)
{
    string directory = Environment.GetEnvironmentVariable("REBOUND_SECURITY_RESULTS") ??
        Path.Combine(AppContext.BaseDirectory, "results", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
    await ElevationChecks.RunAsync(directory, Check);
}

Console.WriteLine($"{passed} checks passed. Windows IPC integration; no Rebound installation modified.");

static async Task<string?> Exchange(string name, string message)
{
    using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await pipe.ConnectAsync(timeout.Token);
    try
    {
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), timeout.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        return await reader.ReadLineAsync(timeout.Token);
    }
    catch (IOException) { return null; }
}
