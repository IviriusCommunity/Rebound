// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32.SafeHandles;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Diagnostics.ToolHelp;
using Windows.Win32.System.Memory;
using Windows.Win32.System.ProcessStatus;
using Windows.Win32.System.Threading;

#pragma warning disable CA1031 // Do not catch general exception types
#pragma warning disable CS0436 // Type conflicts with imported type

namespace Rebound.Core.DLLInjection;

/// <summary>
/// Initializes a new instance of the DLLInjector class with the specified DLL file path.
/// </summary>
/// <param name="dllPath">The full path to the DLL file to be injected. Must not be null or empty.</param>
public class DLLInjector(string dllPath) : IDisposable
{
    readonly string _dllPath = dllPath;
    readonly Lock _gate = new();
    IDisposable? _monitor;
    bool _disposed;

    /// <summary>
    /// Contains the names of processes that are targeted for monitoring or interaction.
    /// </summary>
    /// <remarks>Add process names to this list to specify which processes should be included in the
    /// operation. Use "*" to target all processes. The list is initialized as empty and can be modified at runtime.
    /// If the list is left empty, all processes will be targeted.</remarks>
    public Collection<string> TargetProcesses { get; } = [];

    /// <summary>
    /// Contains the names of processes that are excluded from injection.
    /// </summary>
    /// <remarks>Add process names to this list to specify which processes should be excluded from injection.
    /// The list is initialized as empty and can be modified at runtime.
    /// If the list is left empty, no processes will be excluded.</remarks>
    public Collection<string> ExcludedProcesses { get; } = [];

    /// <summary>
    /// Starts the DLL injection process for existing and newly launched target processes.
    /// Calling this more than once is harmless.
    /// </summary>
    public void StartInjection()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_monitor is not null)
                return;
            _monitor = DLLInjectionAPI.StartMonitoring(_dllPath, TargetProcesses, ExcludedProcesses, 100);
        }
    }

    /// <summary>
    /// Stops monitoring for new processes for this DLL.
    /// </summary>
    public void StopInjection()
    {
        lock (_gate)
        {
            _monitor?.Dispose();
            _monitor = null;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                StopInjection();
                _disposed = true;
            }
        }
    }
}

public static class DLLInjectionAPI
{
    private enum InjectResult
    {
        Success,
        AlreadyLoaded,
        Retry,
        Skip,
        Exited
    }

    // One claim per (process, DLL), so the initial scan, the monitor loop and
    // retry workers can never inject the same process twice.
    private static readonly ConcurrentDictionary<(uint pid, string dllPath), byte> InjectionClaims = new();

    // One live monitor per DLL (not one for the whole process).
    private static readonly ConcurrentDictionary<string, byte> ActiveMonitors = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, (long LastWriteTicks, long Length, ushort Machine)> DllMachineCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly uint CurrentSessionId = ResolveCurrentSessionId();

    private static readonly ushort HostMachine = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 0x8664,
        Architecture.Arm64 => 0xAA64,
        _ => 0
    };

    private static readonly nint CachedLoadLibraryW = ResolveLoadLibraryW();

    private static readonly SemaphoreSlim InjectionSemaphore = new(8);

    private static uint ResolveCurrentSessionId() =>
        PInvoke.ProcessIdToSessionId((uint)System.Environment.ProcessId, out uint sid) ? sid : 0;

    private static nint ResolveLoadLibraryW()
    {
        if (NativeLibrary.TryLoad("kernel32.dll", out nint handle) &&
            NativeLibrary.TryGetExport(handle, "LoadLibraryW", out nint export))
        {
            return export;
        }
        return 0;
    }

    private static readonly HashSet<string> DefaultExcludedProcesses =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "csrss.exe", "winlogon.exe", "smss.exe", "lsass.exe", "dwm.exe", "services.exe",
        Path.GetFileName(System.Environment.ProcessPath ?? "Rebound.ServiceHost.exe")
    ];

    #region Target / exclusion helpers

    private static HashSet<string> BuildExclusionSet(IEnumerable<string>? userExcludedProcesses)
    {
        var exclusions = new HashSet<string>(DefaultExcludedProcesses, StringComparer.OrdinalIgnoreCase);
        if (userExcludedProcesses != null)
        {
            foreach (var proc in userExcludedProcesses)
            {
                if (string.IsNullOrWhiteSpace(proc)) continue;
                var trimmed = proc.Trim();
                if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    trimmed += ".exe";
                exclusions.Add(trimmed);
            }
        }
        return exclusions;
    }

    private static HashSet<string>? NormalizeTargets(IEnumerable<string>? targetProcesses)
    {
        if (targetProcesses == null)
            return null;

        HashSet<string>? normalized = null;

        foreach (var t in targetProcesses)
        {
            if (string.IsNullOrWhiteSpace(t)) continue;

            normalized ??= [with(StringComparer.OrdinalIgnoreCase)];

            var n = t.Trim();
            if (n == "*")
            {
                normalized.Add("*");
                break;
            }
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                n = n[..^4];
            normalized.Add(n);
        }

        return normalized;
    }

    private static bool IsTargetProcess(string processName, HashSet<string>? normalizedTargets)
    {
        // If targets are null, empty, or contain "*", everything matches.
        if (normalizedTargets == null || normalizedTargets.Count == 0 || normalizedTargets.Contains("*"))
            return true;

        if (string.IsNullOrEmpty(processName))
            return false;

        var cleanName = processName;
        if (cleanName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            cleanName = cleanName[..^4];

        return normalizedTargets.Contains(cleanName) || normalizedTargets.Contains(processName);
    }

    #endregion

    /// <summary>
    /// Attempts to enable the SeDebugPrivilege for the current process.
    /// </summary>
    public static unsafe bool TryEnableSeDebugPrivilege(out string? error)
    {
        error = null;

        try
        {
            // The Process object owns its handle; it must not be wrapped in a second owning handle.
            using var self = Process.GetCurrentProcess();

            if (!PInvoke.OpenProcessToken(
                self.SafeHandle,
                TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES | TOKEN_ACCESS_MASK.TOKEN_QUERY,
                out var processToken))
            {
                error = $"OpenProcessToken failed: {Marshal.GetLastWin32Error()}";
                return false;
            }

            try
            {
                if (!PInvoke.LookupPrivilegeValue(null, "SeDebugPrivilege", out var luid))
                {
                    error = $"LookupPrivilegeValue failed: {Marshal.GetLastWin32Error()}";
                    return false;
                }

                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Privileges = new()
                    {
                        e0 = new()
                        {
                            Luid = luid,
                            Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED
                        }
                    }
                };

                if (!PInvoke.AdjustTokenPrivileges(processToken, false, &tp))
                {
                    error = $"AdjustTokenPrivileges failed: {Marshal.GetLastWin32Error()}";
                    return false;
                }

                var last = Marshal.GetLastWin32Error();
                if (last != 0)
                {
                    error = $"AdjustTokenPrivileges succeeded but returned last error {last}";
                    return false;
                }

                return true;
            }
            finally
            {
                processToken.Close();
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    #region Scanning and monitoring

    /// <summary>
    /// Cheap process list (one Toolhelp snapshot, no Process objects), reusing snapshot buffers and unchanged name strings.
    /// </summary>
    internal static unsafe void PopulateProcessSnapshot(ProcessSnapshot snapshot, Dictionary<int, string>? previousNames)
    {
        var entries = snapshot.Entries;
        var names = snapshot.Names;
        entries.Clear();
        names.Clear();

        HANDLE snap = HANDLE.Null;
        try
        {
            snap = PInvoke.CreateToolhelp32Snapshot(CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS, 0);

            if ((nint)snap is 0 or -1)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            var pe = new PROCESSENTRY32W { dwSize = (uint)sizeof(PROCESSENTRY32W) };

            if (!PInvoke.Process32FirstW(snap, &pe))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            do
            {
                int pid = (int)pe.th32ProcessID;
                var rawSpan = new ReadOnlySpan<char>((char*)&pe.szExeFile, 260);
                int nullIndex = rawSpan.IndexOf('\0');
                var exeSpan = nullIndex >= 0 ? rawSpan[..nullIndex] : rawSpan;

                string exeName;
                if (previousNames is not null &&
                    previousNames.TryGetValue(pid, out var cachedName) &&
                    exeSpan.Equals(cachedName.AsSpan(), StringComparison.Ordinal))
                {
                    exeName = cachedName;
                }
                else
                {
                    exeName = new string(exeSpan);
                }

                if (names.TryAdd(pid, exeName))
                    entries.Add(new ProcessEntry(pid, exeName));
            }
            while (PInvoke.Process32NextW(snap, &pe));
        }
        finally
        {
            if ((nint)snap is not (0 or -1))
                _ = PInvoke.CloseHandle(snap);
        }
    }

    /// <summary>
    /// One pass over the process list. Every process not seen before gets its own retrying worker.
    /// </summary>
    private static void ScanOnce(
        string dllPath,
        HashSet<string>? targets,
        HashSet<string> exclusions,
        Dictionary<int, ObservedProcess> tracked,
        bool discoveredAfterStart,
        bool retainClaim,
        CancellationToken ct,
        ProcessSnapshot snapshot,
        List<Task>? workers = null,
        List<int>? departedBuffer = null)
    {
        // A retained process handle pins its identity, including after exit.
        List<int>? departed = departedBuffer;
        departed?.Clear();
        foreach (var (pid, process) in tracked)
        {
            if (snapshot.Names.TryGetValue(pid, out var name) &&
                string.Equals(name, process.Name, StringComparison.OrdinalIgnoreCase) &&
                (process.Handle is null || PInvoke.WaitForSingleObject(process.Handle, 0) == WAIT_EVENT.WAIT_TIMEOUT))
                continue;
            (departed ??= []).Add(pid);
        }
        if (departed is { Count: > 0 })
        {
            for (int i = 0; i < departed.Count; i++)
            {
                int pid = departed[i];
                var process = tracked[pid];
                tracked.Remove(pid);
                process.Dispose();
                InjectionClaims.TryRemove(((uint)pid, dllPath), out _);
            }
            departed.Clear();
        }

        if (workers is { Count: > 0 })
            workers.RemoveAll(static task => task.IsCompleted);
        foreach (var entry in snapshot.Entries)
        {
            if (entry.Pid <= 4 || entry.Pid == System.Environment.ProcessId)
                continue;

            if (tracked.ContainsKey(entry.Pid))
                continue;

            if (exclusions.Contains(entry.ExeName) || !IsTargetProcess(entry.ExeName, targets))
            {
                tracked[entry.Pid] = new ObservedProcess(entry.ExeName, null, null);
                continue;
            }

            // Skip processes outside our session before OpenProcess to avoid cross-session injection and PPL churn.
            if (!PInvoke.ProcessIdToSessionId((uint)entry.Pid, out uint sessionId) ||
                sessionId == 0 ||
                (CurrentSessionId != 0 && sessionId != CurrentSessionId))
            {
                tracked[entry.Pid] = new ObservedProcess(entry.ExeName, null, null);
                continue;
            }

            var identity = ObserveProcess((uint)entry.Pid, entry.ExeName);
            if (identity is null)
                continue;
            tracked[entry.Pid] = identity;
            if (identity.Handle is null)
                continue;

            int capturedPid = entry.Pid;
            string capturedName = entry.ExeName;
            ulong? creationTime = identity.CreationTime;
            var worker = Task.Run(
                () => InjectWithRetryAsync(
                    (uint)capturedPid, capturedName, dllPath, exclusions,
                    discoveredAfterStart, retainClaim, ct, creationTime, capturedName),
                ct);
            workers?.Add(worker);
        }
    }

    /// <summary>
    /// Initiates DLL injection into all currently running processes using the specified DLL path.
    /// </summary>
    public static void InjectIntoExistingProcesses(string dllPath, Collection<string>? targetProcesses, Collection<string>? excludedProcesses)
    {
        var tracked = new Dictionary<int, ObservedProcess>();
        var snapshot = new ProcessSnapshot();
        PopulateProcessSnapshot(snapshot, null);
        try
        {
            ScanOnce(Path.GetFullPath(dllPath), NormalizeTargets(targetProcesses),
                BuildExclusionSet(excludedProcesses), tracked, discoveredAfterStart: false,
                retainClaim: false, CancellationToken.None, snapshot);
        }
        finally { foreach (var process in tracked.Values) process.Dispose(); }
    }

    /// <summary>
    /// Continuously monitors for newly started processes and injects the specified DLL.
    /// The first pass also covers processes that already exist.
    /// </summary>
    public static void MonitorNewProcessesLoop(
        string dllPath,
        Collection<string> targetProcesses,
        Collection<string> excludedProcesses,
        int pollMs = 100,
        CancellationToken cancellationToken = default)
    {
        using var monitor = StartMonitoring(dllPath, targetProcesses, excludedProcesses, pollMs);
        if (monitor is not EmptyMonitor)
            cancellationToken.WaitHandle.WaitOne();
    }

    internal static IDisposable StartMonitoring(string dllPath, IEnumerable<string>? targets,
        IEnumerable<string>? exclusions, int pollMs)
    {
        dllPath = Path.GetFullPath(dllPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pollMs);
        if (!ActiveMonitors.TryAdd(dllPath, 0)) return EmptyMonitor.Instance;
        try { return new MonitorRegistration(dllPath, NormalizeTargets(targets), BuildExclusionSet(exclusions), pollMs); }
        catch { ActiveMonitors.TryRemove(dllPath, out _); throw; }
    }

    private sealed class EmptyMonitor : IDisposable
    {
        internal static readonly EmptyMonitor Instance = new();
        public void Dispose() { }
    }

    private sealed class MonitorRegistration : IDisposable
    {
        private readonly string _path;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Dictionary<int, ObservedProcess> _tracked = [];
        private readonly List<int> _departed = [];
        private readonly List<Task> _workers = [];
        private readonly IDisposable _subscription;
        private bool _firstPass = true;
        private int _disposed;

        internal MonitorRegistration(string path, HashSet<string>? targets, HashSet<string> exclusions, int pollMs)
        {
            _path = path;
            _subscription = SharedProcessMonitor.Subscribe(snapshot =>
            {
                ScanOnce(path, targets, exclusions, _tracked, !_firstPass, retainClaim: true, _cancellation.Token, snapshot, _workers, _departed);
                _firstPass = false;
            }, pollMs);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _subscription.Dispose(); // No scan can enqueue another worker after this returns.
            _cancellation.Cancel();
            try { Task.WhenAll(_workers).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            finally
            {
                foreach (var process in _tracked.Values) process.Dispose();
                _cancellation.Dispose();
                foreach (var key in InjectionClaims.Keys)
                    if (string.Equals(key.dllPath, _path, StringComparison.OrdinalIgnoreCase))
                        InjectionClaims.TryRemove(key, out _);
                ActiveMonitors.TryRemove(_path, out _);
                DllMachineCache.TryRemove(_path, out _);
            }
        }
    }

    private sealed record ObservedProcess(string Name, SafeProcessHandle? Handle, ulong? CreationTime) : IDisposable
    {
        public void Dispose() => Handle?.Dispose();
    }

    private static ObservedProcess? ObserveProcess(uint pid, string name)
    {
        nint raw = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION |
            PROCESS_ACCESS_RIGHTS.PROCESS_SYNCHRONIZE, false, pid);
        if (raw == 0)
            return Marshal.GetLastWin32Error() == 5 ? new(name, null, null) : null;
        SafeProcessHandle? handle = new(raw, true);
        try
        {
            var creation = GetCreationTime(handle);
            if (creation is null) return null;
            var process = new ObservedProcess(name, handle, creation);
            handle = null; // Ownership transfers to the tracked process.
            return process;
        }
        finally { handle?.Dispose(); }
    }

    private static ulong? GetCreationTime(SafeProcessHandle process)
    {
        if (!PInvoke.GetProcessTimes(process, out var creation, out _, out _, out _)) return null;
        return ((ulong)(uint)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime;
    }

    #endregion

    #region Injection

    /// <summary>
    /// Injects into one process, retrying while it is still starting up.
    /// Brand-new processes get a retry window; processes that were already running get a few tries.
    /// </summary>
    private static async Task InjectWithRetryAsync(
        uint pid,
        string exeName,
        string dllPath,
        HashSet<string>? exclusions,
        bool isNewProcess,
        bool retainClaim,
        CancellationToken ct,
        ulong? creationTime = null,
        string? expectedExeName = null)
    {
        var key = (pid, dllPath);

        if (!InjectionClaims.TryAdd(key, 0))
            return;

        int maxAttempts = isNewProcess ? 100 : 3;
        var delay = TimeSpan.FromMilliseconds(isNewProcess ? 100 : 500);
        string? lastReason = null;
        bool keepClaim = false;

        try
        {
            for (int attempt = 1; attempt <= maxAttempts && !ct.IsCancellationRequested; attempt++)
            {
                InjectResult result;
                string? reason;

                using (await ProcessInjectionLocks.EnterAsync(pid, creationTime, ct).ConfigureAwait(false))
                {
                    await InjectionSemaphore.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        (result, reason) = TryInjectOnce(pid, dllPath, 5_000, creationTime, expectedExeName, exclusions);
                    }
                    finally { InjectionSemaphore.Release(); }
                }

                switch (result)
                {
                    case InjectResult.Success:
                        keepClaim = retainClaim;
                        ReboundLogger.WriteToLog(
                            "DLL injection",
                            $"Injected '{Path.GetFileName(dllPath)}' into {exeName} ({pid}) on attempt {attempt}.",
                            LogMessageSeverity.Message);
                        return;

                    case InjectResult.AlreadyLoaded:
                        keepClaim = retainClaim;
                        return;

                    case InjectResult.Exited:
                        return;

                    case InjectResult.Skip:
                        keepClaim = retainClaim;
                        ReboundLogger.WriteToLog(
                            "DLL injection",
                            $"Skipped {exeName} ({pid}): {reason}",
                            LogMessageSeverity.Message);
                        return;
                }

                lastReason = reason;
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }

            if (!ct.IsCancellationRequested && isNewProcess)
            {
                ReboundLogger.WriteToLog(
                    "DLL injection",
                    $"Gave up on {exeName} ({pid}) after {maxAttempts} attempts: {lastReason}",
                    LogMessageSeverity.Message);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "DLL injection",
                $"Injection into {exeName} ({pid}) failed with exception.",
                LogMessageSeverity.Message,
                ex);
        }
        finally
        {
            if (!keepClaim)
                InjectionClaims.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Attempts to asynchronously inject a DLL into the specified process.
    /// </summary>
    public static async Task InjectIntoProcessAsync(Process proc, string dllPath, int injectTimeoutMs = 10_000)
    {
        if (proc == null)
            return;

        int pid = proc.Id;
        string? expectedExeName = null;
        string exeName;

        try
        {
            exeName = proc.ProcessName + ".exe";
            expectedExeName = exeName;
        }
        catch
        {
            exeName = pid.ToString(CultureInfo.CurrentCulture);
        }

        if (DefaultExcludedProcesses.Contains(exeName))
            return;

        using var cts = new CancellationTokenSource(injectTimeoutMs);
        await InjectWithRetryAsync(
            (uint)pid, exeName, dllPath, DefaultExcludedProcesses,
            isNewProcess: false, retainClaim: false, cts.Token,
            creationTime: null, expectedExeName: expectedExeName).ConfigureAwait(false);
    }

    private static (InjectResult Result, string? Reason) TryInjectOnce(
        uint pid,
        string dllPath,
        uint timeoutMs,
        ulong? creationTime = null,
        string? expectedExeName = null,
        HashSet<string>? exclusions = null)
    {
        if (pid <= 4 || pid == (uint)System.Environment.ProcessId)
            return (InjectResult.Skip, "system or self process");

        // Filter cross-session and session 0 processes before OpenProcess to avoid cross-session injection and PPL churn.
        if (!PInvoke.ProcessIdToSessionId(pid, out uint sessionId) ||
            sessionId == 0 ||
            (CurrentSessionId != 0 && sessionId != CurrentSessionId))
        {
            return (InjectResult.Skip, "session 0 or other session process");
        }

        var raw = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_CREATE_THREAD
                | PROCESS_ACCESS_RIGHTS.PROCESS_VM_OPERATION
                | PROCESS_ACCESS_RIGHTS.PROCESS_VM_READ
                | PROCESS_ACCESS_RIGHTS.PROCESS_VM_WRITE
                | PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_INFORMATION,
            false,
            pid);

        if (raw == 0)
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 87) // ERROR_INVALID_PARAMETER (process already exited)
                return (InjectResult.Exited, null);
            if (error == 5) // ERROR_ACCESS_DENIED (PPL / protected process)
                return (InjectResult.Skip, "OpenProcess access denied (protected process)");
            return (InjectResult.Retry, $"OpenProcess failed (error {error})");
        }

        using var hProcess = new SafeProcessHandle(raw, true);
        if (creationTime is not null && GetCreationTime(hProcess) != creationTime)
            return (InjectResult.Exited, "process identity changed");

        if (!PInvoke.GetExitCodeProcess(hProcess, out var exitCode))
        {
            int error = Marshal.GetLastWin32Error();
            return (InjectResult.Retry, $"GetExitCodeProcess failed (error {error})");
        }

        if (exitCode != 259) // STILL_ACTIVE;
            return (InjectResult.Exited, null);

        if (PendingRemoteLoad.IsPending(pid))
            return (InjectResult.Retry, "previous remote load is still pending");

        // Guard against PID reuse into an excluded or different process after OpenProcess.
        string? actualExeName = TryGetProcessImageFileName(hProcess);
        if (actualExeName is not null)
        {
            if (DefaultExcludedProcesses.Contains(actualExeName) ||
                (exclusions is not null && exclusions.Contains(actualExeName)))
            {
                return (InjectResult.Skip, $"excluded process '{actualExeName}'");
            }

            if (!string.IsNullOrEmpty(expectedExeName) &&
                !string.Equals(actualExeName, expectedExeName, StringComparison.OrdinalIgnoreCase))
            {
                return (InjectResult.Exited, $"PID reused by '{actualExeName}'");
            }
        }

        // Injected DLLs are unsigned copies under ProgramData, so LoadLibrary always fails in these processes.
        // A regular code-signing certificate doesn't pass MicrosoftSignedOnly either.
        // TODO: if the hook DLLs get Store-signed, stop skipping StoreSignedOnly-only processes.
        if (OnlyLoadsSignedImages(hProcess))
            return (InjectResult.Skip, "process only loads signed images");

        ushort targetMachine = GetTargetMachine(hProcess);
        ushort dllMachine = ReadDllMachineCached(dllPath);

        if (dllMachine == 0) return (InjectResult.Skip, "invalid DLL image");
        if (targetMachine == 0) return (InjectResult.Retry, "process architecture unavailable");

        if (targetMachine != dllMachine ||
            (HostMachine != 0 && targetMachine != HostMachine))
        {
            string reason =
                $"architecture mismatch (process 0x{targetMachine:X4}, DLL 0x{dllMachine:X4}, host 0x{HostMachine:X4})";
            return (InjectResult.Skip, reason);
        }

        var modules = TryGetModuleNames(hProcess);

        if (modules is null)
            return (InjectResult.Retry, "process module list unavailable");

        if (modules.Contains(Path.GetFileName(dllPath)))
            return (InjectResult.AlreadyLoaded, null);

        if (!modules.Contains("kernel32.dll"))
            return (InjectResult.Retry, "kernel32 is not loaded yet");

        // Before injecting the desired DLL, ensure the MinHook-Detours runtime
        // is loaded once in the target process.
        var libName = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? "minhook-detours.x64.Release.dll"
            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "minhook-detours.ARM64.Release.dll"
                : throw new NotImplementedException();

        if (!modules.Contains(libName))
        {
            var libPath = Path.Combine(Path.GetDirectoryName(dllPath)!, libName);
            var (okLib, errorReasonLib) = InjectCore(hProcess, libPath, timeoutMs);

            if (!okLib)
                return (InjectResult.Retry, errorReasonLib);
        }

        // After injecting the required lib, inject the requested DLL itself
        var (ok, errorReason) = InjectCore(hProcess, dllPath, timeoutMs);

        return ok
            ? (InjectResult.Success, null)
            : (InjectResult.Retry, errorReason);
    }

    private static unsafe string? TryGetProcessImageFileName(SafeHandle hProcess)
    {
        const int bufferLength = 512;
        char* buffer = stackalloc char[bufferLength];
        uint length = PInvoke.GetModuleFileNameEx(
            new HANDLE(hProcess.DangerousGetHandle()),
            default(HMODULE),
            new PWSTR(buffer),
            (uint)bufferLength);

        if (length == 0 || length >= bufferLength - 1)
            return null;

        var span = new ReadOnlySpan<char>(buffer, (int)length);
        int sep = span.LastIndexOfAny('\\', '/');
        return sep >= 0 ? new string(span[(sep + 1)..]) : new string(span);
    }

    private static unsafe bool OnlyLoadsSignedImages(SafeHandle hProcess)
    {
        // PROCESS_MITIGATION_BINARY_SIGNATURE_POLICY flags: MicrosoftSignedOnly, StoreSignedOnly, MitigationOptIn.
        const uint SignedOnlyFlags = 0b111;
        uint flags = 0;
        return PInvoke.GetProcessMitigationPolicy(
                new HANDLE(hProcess.DangerousGetHandle()), PROCESS_MITIGATION_POLICY.ProcessSignaturePolicy, &flags, sizeof(uint))
            && (flags & SignedOnlyFlags) != 0;
    }

    private static ushort GetTargetMachine(SafeHandle hProcess)
    {
        try
        {
            if (!PInvoke.IsWow64Process2(hProcess, out var processMachine, out var nativeMachine))
                return 0;

            // processMachine is 0 (IMAGE_FILE_MACHINE_UNKNOWN) when the process runs natively.
            return (ushort)(processMachine != 0 ? processMachine : nativeMachine);
        }
        catch
        {
            return 0;
        }
    }

    private static ushort ReadDllMachineCached(string dllPath)
    {
        try
        {
            var info = new FileInfo(dllPath);
            if (!info.Exists)
                return 0;

            long ticks = info.LastWriteTimeUtc.Ticks;
            long length = info.Length;

            if (DllMachineCache.TryGetValue(dllPath, out var cached) &&
                cached.LastWriteTicks == ticks &&
                cached.Length == length)
            {
                return cached.Machine;
            }

            ushort machine = ReadDllMachine(dllPath);
            if (machine != 0 && ActiveMonitors.ContainsKey(dllPath))
                DllMachineCache[dllPath] = (ticks, length, machine);
            return machine;
        }
        catch
        {
            return ReadDllMachine(dllPath);
        }
    }

    private static ushort ReadDllMachine(string dllPath)
    {
        try
        {
            using var fs = new FileStream(
                dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(fs);

            if (fs.Length < 0x40)
                return 0;

            fs.Seek(0x3C, SeekOrigin.Begin);
            int peHeaderOffset = reader.ReadInt32();
            if (peHeaderOffset < 0 || peHeaderOffset + 6 > fs.Length)
                return 0;

            fs.Seek(peHeaderOffset, SeekOrigin.Begin);

            if (reader.ReadUInt32() != 0x00004550) // "PE\0\0"
                return 0;

            return reader.ReadUInt16();
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// File names of every module loaded in the process, or null if the list
    /// cannot be read yet (typical for a process that is still being created).
    /// </summary>
    private unsafe static HashSet<string>? TryGetModuleNames(SafeHandle hProcess)
    {
        Span<nint> modules = stackalloc nint[256];

        for (int pass = 0; pass < 2; pass++)
        {
            if (!PInvoke.EnumProcessModulesEx(
                hProcess,
                MemoryMarshal.AsBytes(modules),
                out var needed,
                ENUM_PROCESS_MODULES_EX_FLAGS.LIST_MODULES_ALL))
            {
                return null;
            }

            int count = checked((int)(needed / (uint)sizeof(nint)));

            if (count == 0)
                return null;

            if (count > modules.Length)
            {
                if (pass == 1)
                    return null;

                modules = new nint[count + 32];
                continue;
            }

            var names = new HashSet<string>(count, StringComparer.OrdinalIgnoreCase);
            const int bufferLength = 512;
            char* pBuffer = stackalloc char[bufferLength];

            for (int i = 0; i < count; i++)
            {
                uint length = PInvoke.GetModuleFileNameEx(
                    new(hProcess.DangerousGetHandle()),
                    (HMODULE)modules[i],
                    new PWSTR(pBuffer),
                    (uint)bufferLength);

                if (length == 0 || length >= bufferLength - 1)
                    continue;

                var span = new ReadOnlySpan<char>(pBuffer, (int)length);
                int sep = span.LastIndexOfAny('\\', '/');
                names.Add(sep >= 0 ? new string(span[(sep + 1)..]) : new string(span));
            }

            return names;
        }

        return null;
    }

    private static unsafe (bool Ok, string? Error) InjectCore(
        SafeProcessHandle hProcess, string dllPath, uint waitTimeoutMs)
    {
        nint loadLibraryW = CachedLoadLibraryW;

        if (loadLibraryW == 0)
            return (false, "LoadLibraryW address not found");

        uint pid = PInvoke.GetProcessId(hProcess);

        ReadOnlySpan<byte> dllPathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");

        var allocMem = PInvoke.VirtualAllocEx(
            hProcess, null, (uint)dllPathBytes.Length,
            VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT | VIRTUAL_ALLOCATION_TYPE.MEM_RESERVE,
            PAGE_PROTECTION_FLAGS.PAGE_READWRITE);

        if ((nint)allocMem == 0)
            return (false, "VirtualAllocEx failed");

        if (!PInvoke.WriteProcessMemory(hProcess, allocMem, dllPathBytes))
        {
            PInvoke.VirtualFreeEx(hProcess, allocMem, 0, VIRTUAL_FREE_TYPE.MEM_RELEASE);
            return (false, "WriteProcessMemory failed");
        }

        var loadLibraryFunc = (delegate* unmanaged[Stdcall]<void*, uint>)loadLibraryW;
        using var hThread = PInvoke.CreateRemoteThread(hProcess, null, 0, loadLibraryFunc, allocMem, 0);

        if (hThread.IsInvalid)
        {
            PInvoke.VirtualFreeEx(hProcess, allocMem, 0, VIRTUAL_FREE_TYPE.MEM_RELEASE);
            return (false, "CreateRemoteThread failed");
        }

        var waitResult = PInvoke.WaitForSingleObject(hThread, waitTimeoutMs);

        if (waitResult == WAIT_EVENT.WAIT_TIMEOUT)
        {
            // Keep both handles and release the path only after the remote thread exits.
            PendingRemoteLoad.Track(pid, hProcess, hThread, (nint)allocMem);
            return (false, "remote LoadLibraryW timed out");
        }

        if (waitResult != WAIT_EVENT.WAIT_OBJECT_0)
        {
            PendingRemoteLoad.Track(pid, hProcess, hThread, (nint)allocMem);
            return (false, $"WaitForSingleObject returned {waitResult}");
        }

        if (!PInvoke.GetExitCodeThread(hThread, out var threadExitCode))
        {
            var error = Marshal.GetLastWin32Error();
            PInvoke.VirtualFreeEx(hProcess, allocMem, 0, VIRTUAL_FREE_TYPE.MEM_RELEASE);
            return (false, $"GetExitCodeThread failed: {error}");
        }

        PInvoke.VirtualFreeEx(
            hProcess, allocMem, 0, VIRTUAL_FREE_TYPE.MEM_RELEASE);

        ReboundLogger.WriteToLog(
            "DLL injection",
            $"Remote LoadLibraryW completed: PID={pid}, " +
            $"threadExitCode=0x{threadExitCode:X8}",
            LogMessageSeverity.Message);

        if (threadExitCode != 0)
            return (true, null);

        // On 64-bit Windows, GetExitCodeThread truncates the HMODULE to 32 bits;
        // verify whether the DLL loaded at a 4 GiB-aligned address before failing.
        var postModules = TryGetModuleNames(hProcess);
        if (postModules is not null && postModules.Contains(Path.GetFileName(dllPath)))
            return (true, null);

        return (false, "remote LoadLibraryW returned 0");
    }

    /// <summary>
    /// Injects the DLL into a single process by id (single attempt, no retries).
    /// </summary>
    public static bool Inject(uint pid, string dllPath, uint waitTimeoutMs = 10_000)
    {
        try
        {
            var (result, _) = TryInjectOnce(pid, dllPath, waitTimeoutMs);
            return result is InjectResult.Success or InjectResult.AlreadyLoaded;
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "DLL injector",
                "Exception during injection.",
                LogMessageSeverity.Message,
                ex);
            return false;
        }
    }

    public static bool CanOpenProcess(int pid)
    {
        nint handle = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_CREATE_THREAD
            | PROCESS_ACCESS_RIGHTS.PROCESS_VM_OPERATION
            | PROCESS_ACCESS_RIGHTS.PROCESS_VM_READ
            | PROCESS_ACCESS_RIGHTS.PROCESS_VM_WRITE
            | PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_INFORMATION, false, (uint)pid);

        if (handle == 0)
            return false;

        _ = PInvoke.CloseHandle((HANDLE)handle);
        return true;
    }

    #endregion
}
