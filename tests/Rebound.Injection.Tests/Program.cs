using Rebound.Core.DLLInjection;
using Rebound.Core.DLLInjection.Structure;
using Rebound.Core.IPC;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Windows.Win32;
using Windows.Win32.Security;

string root = Path.GetFullPath(args.FirstOrDefault(arg => !arg.StartsWith("--")) ?? ".");
string fixtures = Path.Combine(root, "artifacts/injection-tests/native", RuntimeInformation.ProcessArchitecture.ToString());
string targetExe = Path.Combine(fixtures, "Rebound.Injection.Target.exe");
string probeDll = Path.Combine(fixtures, "Rebound.Injection.Probe.dll");
bool filesystemOnly = args.Contains("--filesystem-only");
if (!filesystemOnly && (!File.Exists(targetExe) || !File.Exists(probeDll))) throw new Exception("Run Build-Native.ps1 first.");
byte[] directoryFixture = filesystemOnly ? Encoding.ASCII.GetBytes("Directory-monitor test data; never loaded as a DLL.") : File.ReadAllBytes(probeDll);
string runs = Path.Combine(root, "artifacts/injection-tests/run-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(runs);
var checks = new List<string>();
void Check(bool value, string message)
{
    if (!value) throw new Exception("FAIL: " + message);
    checks.Add(message); Console.WriteLine("PASS: " + message);
}
async Task Until(Func<Task<bool>> condition, string message, int seconds = 10)
{
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed.TotalSeconds < seconds)
    {
        if (await condition()) { Check(true, message); return; }
        await Task.Delay(25);
    }
    throw new Exception("TIMEOUT: " + message);
}
string NewDirectory(string name)
{
    string path = Path.Combine(runs, name + "-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path); return path;
}
void StageRuntime(string directory) => File.Copy(Path.Combine(root,
    $"src/core/forge/Rebound.Forge.Assets/Libs/minhook-detours.{RuntimeInformation.ProcessArchitecture}.Release.dll"),
    Path.Combine(directory, $"minhook-detours.{RuntimeInformation.ProcessArchitecture}.Release.dll"), true);

void SaveResults()
{
    File.WriteAllText(Path.Combine(runs, "results.json"), JsonSerializer.Serialize(new
    {
        Checks = checks.Count, Passed = checks, FilesystemOnly = filesystemOnly,
        Administrator = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
        Runtime = RuntimeInformation.FrameworkDescription, Architecture = RuntimeInformation.ProcessArchitecture.ToString()
    }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Completed {checks.Count} checks. Results: {runs}");
}

if (args.Contains("--service-host-only"))
{
    await ServiceHostIntegration.RunAsync(targetExe, probeDll, Check, Until);
    SaveResults();
    return;
}

// Actual FileSystemWatcher notifications, including duplicate copies and metadata-only changes.
{
    string source = NewDirectory("source"), clones = NewDirectory("clones");
    var active = new ConcurrentDictionary<string, byte>();
    int starts = 0, stops = 0;
    using var watcher = new DllDirectoryMonitor(source, clones, (path, metadata) =>
    {
        if (!File.Exists(path + ".active")) throw new Exception("Generation was not published before starting.");
        active[path] = 0; Interlocked.Increment(ref starts);
        return new CallbackLease(() => { active.TryRemove(path, out _); Interlocked.Increment(ref stops); });
    }, _ => { });
    string dll = Path.Combine(source, "test.dll"), meta = Path.ChangeExtension(dll, ".dllmeta");
    File.WriteAllBytes(dll, directoryFixture);
    File.WriteAllText(meta, new DllMeta(["first.exe"], []).Serialize());
    await Until(() => Task.FromResult(Volatile.Read(ref starts) == 1), "One generation for the initial DLL/metadata burst");
    for (int i = 0; i < 5; i++) { File.WriteAllBytes(dll, directoryFixture); File.SetLastWriteTimeUtc(meta, DateTime.UtcNow); }
    await Task.Delay(650);
    Check(starts == 1 && stops == 0 && active.Count == 1, "Identical rewrites and timestamps do not reload the DLL");
    File.WriteAllText(meta, new DllMeta(["second.exe"], []).Serialize());
    await Until(() => Task.FromResult(starts == 2 && stops == 1 && active.Count == 1), "Metadata-only changes replace exactly one generation");
    Check(Directory.GetFiles(clones, "*.active").Length == 1 && Directory.GetFiles(clones, "*.dll").Length == 1,
        "Replaced clone and lease are removed");
    File.WriteAllText(meta, "malformed");
    await Until(() => Task.FromResult(stops == 2 && active.IsEmpty), "Malformed metadata revokes the previous generation");
    File.WriteAllText(meta, new DllMeta(["third.exe"], []).Serialize());
    await Until(() => Task.FromResult(starts == 3), "Valid metadata recovers after a malformed write");
    File.Move(dll, Path.Combine(source, "renamed.dll"));
    File.Move(meta, Path.Combine(source, "renamed.dllmeta"));
    await Until(() => Task.FromResult(starts == 4 && stops == 3 && active.Count == 1), "Rename removes the old registration and activates the new path");
    File.Delete(Path.Combine(source, "renamed.dll"));
    await Until(() => Task.FromResult(stops == 4 && active.IsEmpty), "Deletion cancels the registration tracked by its original path");
}

// A failed lease revocation must still stop this registration and every other one.
{
    string source = NewDirectory("shutdown-source"), clones = NewDirectory("shutdown-clones");
    var active = new ConcurrentDictionary<string, byte>();
    int stops = 0, notifications = 0;
    using var watcher = new DllDirectoryMonitor(source, clones, (path, _) =>
    {
        active[path] = 0;
        return new CallbackLease(() => Interlocked.Increment(ref stops));
    }, _ => Interlocked.Increment(ref notifications));
    string first = Path.Combine(source, "first.dll");
    File.WriteAllBytes(first, directoryFixture);
    File.WriteAllText(Path.ChangeExtension(first, ".dllmeta"), new DllMeta(["unused.exe"], []).Serialize());
    await Until(() => Task.FromResult(active.Count == 1), "First shutdown registration starts");
    string lockedLease = active.Keys.Single() + ".active";
    string second = Path.Combine(source, "second.dll");
    File.WriteAllBytes(second, directoryFixture);
    File.WriteAllText(Path.ChangeExtension(second, ".dllmeta"), new DllMeta(["unused.exe"], []).Serialize());
    await Until(() => Task.FromResult(active.Count == 2), "Second shutdown registration starts");
    using (var blockedDeletion = new FileStream(lockedLease, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        watcher.Dispose();
        Check(stops == 2, "Locked lease does not prevent cancellation of either registration");
        Check(notifications == 2, "Shutdown attempts both removal notifications despite a locked lease");
        Check(Directory.GetFiles(clones, "*.active").Select(Path.GetFileName)
                .SequenceEqual(new[] { Path.GetFileName(lockedLease) }, StringComparer.OrdinalIgnoreCase),
            "Shutdown removes the other lease when one deletion fails");
    }
    File.Delete(lockedLease);
    File.Delete(lockedLease[..^".active".Length]);
}

// A failed startup leaves no published generation behind and can recover on a new write.
{
    string source = NewDirectory("failed-start-source"), clones = NewDirectory("failed-start-clones");
    int attempts = 0, stops = 0;
    using var watcher = new DllDirectoryMonitor(source, clones, (_, _) =>
    {
        if (Interlocked.Increment(ref attempts) == 1) throw new InvalidOperationException("Expected startup failure.");
        return new CallbackLease(() => Interlocked.Increment(ref stops));
    }, _ => { });
    string dll = Path.Combine(source, "failed.dll"), meta = Path.ChangeExtension(dll, ".dllmeta");
    File.WriteAllBytes(dll, directoryFixture);
    File.WriteAllText(meta, new DllMeta(["unused.exe"], []).Serialize());
    await Until(() => Task.FromResult(Volatile.Read(ref attempts) == 1 && Directory.GetFiles(clones).Length == 0),
        "Failed startup removes its clone and lease");
    File.WriteAllText(meta, new DllMeta(["changed.exe"], []).Serialize());
    await Until(() => Task.FromResult(Volatile.Read(ref attempts) == 2), "A subsequent write recovers from startup failure");
    watcher.Dispose();
    Check(stops == 1 && Directory.GetFiles(clones).Length == 0, "Recovered registration shuts down without leftover files");
}

if (filesystemOnly) { SaveResults(); return; }

// Native controller identity and lease protocol, through the real injection API.
foreach (bool standard in args.Contains("--standard") ? new[] { false, true } : new[] { false })
{
    string mode = standard ? "medium" : "current";
    string directory = NewDirectory(mode);
    StageRuntime(directory);
    InjectionControllerContext.Write(directory);
    string clone = Path.Combine(directory, "LeaseProbe.dll");
    File.Copy(probeDll, clone);
    File.WriteAllBytes(clone + ".active", []);
    await using var target = await TargetProcess.StartAsync(targetExe, standard);
    if (standard)
    {
        if (!PInvoke.OpenProcessToken(target.Process.SafeHandle, TOKEN_ACCESS_MASK.TOKEN_QUERY, out var token))
            throw new Exception("Could not inspect the native peer token.");
        using (token)
            Check(TestTokens.Integrity(token) == "S-1-16-8192", "Native peer really runs at medium integrity");
    }
    using (var injector = new DLLInjector(clone))
    {
        injector.TargetProcesses.Add("Rebound.Injection.Target.exe");
        injector.StartInjection();
        await Until(async () => await target.CommandAsync("state " + Path.GetFileName(clone)) == "1",
            $"{mode}: real DLL injected and its controller identity accepted");
        injector.StartInjection();
        injector.StopInjection();
        await using var afterStop = await TargetProcess.StartAsync(targetExe, standard);
        await Task.Delay(350);
        Check(await afterStop.CommandAsync("has " + Path.GetFileName(clone)) == "missing",
            $"{mode}: a stopped monitor does not inject into new processes");
        injector.StartInjection();
        await Until(async () => await afterStop.CommandAsync("state " + Path.GetFileName(clone)) == "1",
            $"{mode}: restarted monitor covers processes which started while stopped");
        Check(await target.CommandAsync("state " + Path.GetFileName(clone)) == "1", $"{mode}: repeated start/stop does not duplicate a loaded DLL");
        File.Delete(clone + ".active");
        await Until(async () => await target.CommandAsync("has " + Path.GetFileName(clone)) == "missing",
            $"{mode}: generation revocation unloads the real DLL without polling", 6);
    }

    string rejected = Path.Combine(directory, "RejectedProbe.dll");
    File.Copy(probeDll, rejected);
    Check(DLLInjectionAPI.Inject((uint)target.Process.Id, rejected), $"{mode}: unleased DLL load reaches native initialization");
    await Until(async () => await target.CommandAsync("has " + Path.GetFileName(rejected)) == "missing",
        $"{mode}: missing lease refuses activation and unloads");

    string wrongIdentity = Path.Combine(directory, "WrongIdentity.dll");
    File.Copy(probeDll, wrongIdentity); File.WriteAllBytes(wrongIdentity + ".active", []);
    using (var current = Process.GetCurrentProcess())
        File.WriteAllText(Path.Combine(directory, InjectionControllerContext.FileName),
            string.Create(CultureInfo.InvariantCulture, $"{current.Id} {current.StartTime.ToFileTimeUtc() + 1}\n"));
    Check(DLLInjectionAPI.Inject((uint)target.Process.Id, wrongIdentity), $"{mode}: wrong-identity DLL load reaches native initialization");
    await Until(async () => await target.CommandAsync("has " + Path.GetFileName(wrongIdentity)) == "missing",
        $"{mode}: PID with the wrong creation time is rejected", 6);
    InjectionControllerContext.Write(directory);
}

// Concurrent features must not add one explicit dependency reference per feature.
{
    string directory = NewDirectory("concurrent"); StageRuntime(directory); InjectionControllerContext.Write(directory);
    await using var target = await TargetProcess.StartAsync(targetExe);
    var injectors = new List<DLLInjector>();
    var paths = new List<string>();
    try
    {
        for (int i = 0; i < 3; i++)
        {
            string path = Path.Combine(directory, $"Concurrent{i}.dll"); paths.Add(path);
            File.Copy(probeDll, path); File.WriteAllBytes(path + ".active", []);
            var injector = new DLLInjector(path); injectors.Add(injector);
            injector.TargetProcesses.Add("Rebound.Injection.Target.exe"); injector.StartInjection();
        }
        foreach (string path in paths)
            await Until(async () => await target.CommandAsync("state " + Path.GetFileName(path)) == "1", "Concurrent feature activates: " + Path.GetFileName(path));
        foreach (var injector in injectors) injector.Dispose();
        foreach (string path in paths) File.Delete(path + ".active");
        foreach (string path in paths)
            await Until(async () => await target.CommandAsync("has " + Path.GetFileName(path)) == "missing", "Concurrent feature unloads: " + Path.GetFileName(path));
        string runtime = $"minhook-detours.{RuntimeInformation.ProcessArchitecture}.Release.dll";
        Check(await target.CommandAsync("release " + runtime) == "released" && await target.CommandAsync("has " + runtime) == "missing",
            "Three concurrent features retain only one explicit runtime-loader reference");
    }
    finally { foreach (var injector in injectors) injector.Dispose(); }
}

// A real loader-lock delay must not leave a stale activated generation or its path allocation.
{
    string directory = NewDirectory("late-load"); StageRuntime(directory); InjectionControllerContext.Write(directory);
    await using var target = await TargetProcess.StartAsync(targetExe);
    string runtime = Path.Combine(directory, $"minhook-detours.{RuntimeInformation.ProcessArchitecture}.Release.dll");
    Check(await target.CommandAsync("load " + runtime) == "loaded", "Late-load fixture preloads the dependency");
    string clone = Path.Combine(directory, "LateLease.dll"); File.Copy(probeDll, clone); File.WriteAllBytes(clone + ".active", []);
    int originalThreads = target.Process.Threads.Count;
    Task<string> slow = target.CommandAsync("load " + Path.Combine(fixtures, "Rebound.Injection.Slow.dll"));
    await Task.Delay(150);
    Check(!DLLInjectionAPI.Inject((uint)target.Process.Id, clone, 150), "Real loader-lock contention reaches the remote-thread timeout");
    target.Process.Refresh();
    Check(target.Process.Threads.Count > originalThreads, "A real remote load is still pending when the timeout is reported");
    // Completion tracking must survive collection while the native loader is blocked.
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    File.Delete(clone + ".active");
    Check(await slow == "loaded", "Blocked loader finishes normally");
    await Until(async () => await target.CommandAsync("has " + Path.GetFileName(clone)) == "missing", "Revoked late load never remains activated");
    await Until(async () => await target.CommandAsync("buffers " + Path.GetFileName(clone)) == "0", "Completed late load releases its remote path allocation", 4);
}

// A separate controller really exits. Its PID/name is never polled by the DLL.
{
    string directory = NewDirectory("controller-exit"); StageRuntime(directory);
    await using var controller = await TargetProcess.StartAsync(targetExe);
    await using var target = await TargetProcess.StartAsync(targetExe);
    File.WriteAllText(Path.Combine(directory, InjectionControllerContext.FileName),
        string.Create(CultureInfo.InvariantCulture, $"{controller.Process.Id} {controller.Process.StartTime.ToFileTimeUtc()}\n"));
    string clone = Path.Combine(directory, "ControllerProbe.dll"); File.Copy(probeDll, clone); File.WriteAllBytes(clone + ".active", []);
    Check(DLLInjectionAPI.Inject((uint)target.Process.Id, clone), "Controller-exit DLL injection succeeds");
    await Until(async () => await target.CommandAsync("state " + Path.GetFileName(clone)) == "1", "Independent controller identity is accepted");
    await controller.ExitAsync();
    await using var replacement = await TargetProcess.StartAsync(targetExe);
    File.WriteAllText(Path.Combine(directory, InjectionControllerContext.FileName),
        string.Create(CultureInfo.InvariantCulture, $"{replacement.Process.Id} {replacement.Process.StartTime.ToFileTimeUtc()}\n"));
    await Task.Delay(3400);
    Check(await target.CommandAsync("state " + Path.GetFileName(clone)) == "1", "Controller replacement within the allowance preserves the loaded DLL");
    await replacement.ExitAsync();
    await Until(async () => await target.CommandAsync("has " + Path.GetFileName(clone)) == "missing",
        "Controller exit unloads after the restart allowance", 7);
}

if (args.Contains("--real-hooks"))
{
    string directory = NewDirectory("real-hooks"); StageRuntime(directory); InjectionControllerContext.Write(directory);
    using var notifications = new PipeHost("REBOUND_DLL_INJECTION", AccessLevel.Everyone);
    Task notificationsTask = notifications.StartAsync();
    await using var target = await TargetProcess.StartAsync(targetExe, args.Contains("--standard"));
    var clones = new List<string>();
    var launchedApps = new HashSet<int>();
    string associations = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData),
        "Rebound", Path.GetFileName(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)), "ProgramAssociations");
    Directory.CreateDirectory(associations);
    string requested = "rebound-injection-test-" + Guid.NewGuid().ToString("N") + ".exe";
    string association = Path.Combine(associations, requested + ".prassoc");
    try
    {
        // Start Launcher first: the first MinHook initializer must not tear down
        // the process-wide runtime while another feature still owns hooks.
        foreach (string feature in new[] { "Launcher", "About", "Run" })
        {
            string filename = $"Rebound.Forge.Hooks.{feature}.{RuntimeInformation.ProcessArchitecture}.dll";
            string clone = Path.Combine(directory, filename); clones.Add(clone);
            File.Copy(Path.Combine(root, "src/core/forge/Rebound.Forge.Assets/Modding/DLLs", filename), clone);
            File.WriteAllBytes(clone + ".active", []);
            Check(DLLInjectionAPI.Inject((uint)target.Process.Id, clone), feature + ": production DLL loads");
            await Until(async () => await target.CommandAsync("state " + filename) == "1", feature + ": production hooks report Running");
        }

        async Task Activate(string command, string application)
        {
            var before = Process.GetProcessesByName(application).Select(p => { using (p) return p.Id; }).ToHashSet();
            Check(await target.CommandAsync(command, 25) == "ok", "Native call returns through " + command.Split(' ')[0] + " hook");
            await Until(async () =>
            {
                foreach (var p in Process.GetProcessesByName(application))
                {
                    using (p)
                    {
                        if (!before.Contains(p.Id)) launchedApps.Add(p.Id);
                        if (await target.CommandAsync("visible " + p.Id) == "1" && p.Responding) return true;
                    }
                }
                return false;
            }, application + ": real packaged application has a visible responding window", 25);
        }
        await Activate("about", "Rebound.About");
        var existingShell = Process.GetProcessesByName("Rebound.Shell").Select(p => { using (p) return p.Id; }).ToHashSet();
        Check(await target.CommandAsync("execute rebound-shell:") == "ok", "Shell startup requested before testing Run redirection");
        await Until(async () => await target.CommandAsync("pipe REBOUND_SHELL_ACTIONS") == "ready", "Shell action pipe is ready", 25);
        foreach (var application in Process.GetProcessesByName("Rebound.Shell"))
            using (application) if (!existingShell.Contains(application.Id)) launchedApps.Add(application.Id);
        await Activate("run", "Rebound.Shell");
        File.WriteAllText(association, "AUMID=Rebound.About_rcz2tbwv5qzb8!App", new UTF8Encoding(false));
        await Activate("execute " + requested, "Rebound.About");
        File.Delete(clones[0] + ".active");
        await Until(async () => await target.CommandAsync("has " + Path.GetFileName(clones[0])) == "missing",
            "First MinHook initializer unloads independently", 10);
        await Activate("about", "Rebound.About");
        await Activate("run", "Rebound.Shell");
        foreach (string clone in clones) File.Delete(clone + ".active");
        foreach (string clone in clones)
            await Until(async () => await target.CommandAsync("has " + Path.GetFileName(clone)) == "missing",
                "Production hook safely unloads: " + Path.GetFileName(clone), 10);
        Check(await target.CommandAsync("ping") == "ok", "Native target remains responsive after all production hooks unload");
    }
    finally
    {
        File.Delete(association);
        foreach (string clone in clones) File.Delete(clone + ".active");
        foreach (int id in launchedApps)
        {
            try
            {
                using var application = Process.GetProcessById(id);
                application.CloseMainWindow();
                if (!application.WaitForExit(3000)) application.Kill();
            }
            catch (ArgumentException) { }
        }
    }
}

if (args.Contains("--stress"))
{
    string directory = NewDirectory("native-idle"); StageRuntime(directory); InjectionControllerContext.Write(directory);
    await using var target = await TargetProcess.StartAsync(targetExe);
    var paths = new List<string>();
    int beforeHandles = target.Process.HandleCount;
    for (int i = 0; i < 100; i++)
    {
        string clone = Path.Combine(directory, $"Idle{i}.dll"); paths.Add(clone);
        File.Copy(probeDll, clone); File.WriteAllBytes(clone + ".active", []);
        if (!DLLInjectionAPI.Inject((uint)target.Process.Id, clone)) throw new Exception("Stress injection failed.");
    }
    await Until(async () => await target.CommandAsync("state Idle99.dll") == "1", "One hundred native lifetime coordinators are active");
    target.Process.Refresh();
    TimeSpan beforeCpu = target.Process.TotalProcessorTime;
    var duration = Stopwatch.StartNew();
    await Task.Delay(4000);
    target.Process.Refresh();
    double cpuMsPerSecond = (target.Process.TotalProcessorTime - beforeCpu).TotalMilliseconds / duration.Elapsed.TotalSeconds;
    File.WriteAllText(Path.Combine(runs, "native-idle.json"), JsonSerializer.Serialize(new { Coordinators = 100, CpuMsPerSecond = cpuMsPerSecond }));
    Console.WriteLine($"100 injected lifetime coordinators: {cpuMsPerSecond:F3} ms CPU/s.");
    foreach (string path in paths) File.Delete(path + ".active");
    await Until(async () =>
    {
        foreach (string path in paths)
            if (await target.CommandAsync("has " + Path.GetFileName(path)) != "missing") return false;
        return true;
    }, "All one hundred native DLLs unload after revocation", 15);
    await Task.Delay(250);
    target.Process.Refresh();
    Check(target.Process.HandleCount <= beforeHandles + 6, "Native lifetime process/change/event handles return to baseline after unloading");
}

SaveResults();

internal sealed class CallbackLease(Action dispose) : IDisposable
{
    private Action? _dispose = dispose;
    public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
}
