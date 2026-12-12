// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32.SafeHandles;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.System.Memory;

namespace Rebound.Core.DLLInjection;

/// <summary>Retains a timed-out remote load until its thread can no longer read the argument.</summary>
internal sealed class PendingRemoteLoad
{
    private sealed class ThreadWaitHandle(nint thread) : WaitHandle
    {
        internal void Initialize() => SafeWaitHandle = new SafeWaitHandle(thread, false);
    }

    private static readonly ConcurrentDictionary<long, PendingRemoteLoad> Live = new();
    private static long _nextId;
    private readonly long _id = Interlocked.Increment(ref _nextId);
    private readonly uint _pid;
    private readonly SafeProcessHandle _process;
    private readonly SafeHandle _thread;
    private readonly nint _buffer;
    private readonly ThreadWaitHandle _wait;
    private readonly Lock _registrationGate = new();
    private RegisteredWaitHandle? _registration;
    private bool _processRetained;
    private bool _threadRetained;
    private int _released;

    private PendingRemoteLoad(uint pid, SafeProcessHandle process, SafeHandle thread, nint buffer)
    {
        _pid = pid; _process = process; _thread = thread; _buffer = buffer;
        _wait = new ThreadWaitHandle(thread.DangerousGetHandle());
        _wait.Initialize();
    }

    internal static bool IsPending(uint pid) => !Live.IsEmpty && Live.Any(item => item.Value._pid == pid);

    internal static void Track(uint pid, SafeProcessHandle process, SafeHandle thread, nint buffer)
    {
        var pending = new PendingRemoteLoad(pid, process, thread, buffer);
        try
        {
            process.DangerousAddRef(ref pending._processRetained);
            thread.DangerousAddRef(ref pending._threadRetained);
            Live[pending._id] = pending;
            // The thread may already be signaled. Publish the registration before
            // its callback can release it, and retain it for deterministic cleanup.
            lock (pending._registrationGate)
                pending._registration = ThreadPool.RegisterWaitForSingleObject(pending._wait,
                    static (state, _) => ((PendingRemoteLoad)state!).Complete(), pending, Timeout.Infinite, true);
        }
        catch (Exception ex)
        {
            pending.Release();
            // Without a completion signal, retain the remote allocation rather than free a live argument.
            ReboundLogger.WriteToLog("DLL injection", "Could not monitor a pending remote load.", LogMessageSeverity.Error, ex);
        }
    }

    private unsafe void Complete()
    {
        try
        {
            // The retained reference keeps this raw process handle valid after the caller's Dispose.
            using var process = new SafeProcessHandle(_process.DangerousGetHandle(), false);
            PInvoke.VirtualFreeEx(process, (void*)_buffer, 0, VIRTUAL_FREE_TYPE.MEM_RELEASE);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog("DLL injection", "Could not release a completed remote load.", LogMessageSeverity.Warning, ex);
        }
        finally { Release(); }
    }

    private void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        lock (_registrationGate)
        {
            _registration?.Unregister(null);
            _registration = null;
        }
        Live.TryRemove(_id, out _);
        _wait.Dispose();
        if (_threadRetained) _thread.DangerousRelease();
        if (_processRetained) _process.DangerousRelease();
    }
}
