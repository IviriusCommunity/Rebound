// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

namespace Rebound.Core.DLLInjection;

/// <summary>Serializes dependency checks and loads in one process; different processes still run concurrently.</summary>
internal static class ProcessInjectionLocks
{
    private sealed class Entry
    {
        internal readonly SemaphoreSlim Semaphore = new(1, 1);
        internal int Users;
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<(uint Pid, ulong? Creation), Entry> Entries = [];

    internal static async Task<IDisposable> EnterAsync(uint pid, ulong? creation, CancellationToken token)
    {
        var key = (pid, creation);
        Entry entry;
        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out entry!)) Entries.Add(key, entry = new Entry());
            entry.Users++;
        }
        try { await entry.Semaphore.WaitAsync(token).ConfigureAwait(false); }
        catch { Release(key, entry, false); throw; }
        return new Lease(() => Release(key, entry, true));
    }

    private static void Release((uint Pid, ulong? Creation) key, Entry entry, bool acquired)
    {
        if (acquired) entry.Semaphore.Release();
        lock (Gate)
        {
            if (--entry.Users != 0) return;
            Entries.Remove(key);
            entry.Semaphore.Dispose();
        }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
