// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

namespace Rebound.Core.DLLInjection;

internal readonly record struct ProcessEntry(int Pid, string ExeName);

internal sealed class ProcessSnapshot(List<ProcessEntry> entries)
{
    internal IReadOnlyList<ProcessEntry> Entries { get; } = entries;
    internal Dictionary<int, string> Names { get; } = entries.ToDictionary(entry => entry.Pid, entry => entry.ExeName);
}

/// <summary>One process-list snapshot and one waiting thread, regardless of the number of DLLs.</summary>
internal static class SharedProcessMonitor
{
    private static readonly Lock Gate = new();
    private static readonly List<Subscription> Subscriptions = [];
    private static readonly AutoResetEvent Changed = new(false);
    private static Task? _loop;

    internal static IDisposable Subscribe(Action<ProcessSnapshot> callback, int pollMs)
    {
        var subscription = new Subscription(callback, pollMs);
        lock (Gate)
        {
            Subscriptions.Add(subscription);
            _loop ??= Task.Factory.StartNew(Run, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Changed.Set();
        }
        return subscription;
    }

    private static void Run()
    {
        while (true)
        {
            lock (Gate)
            {
                if (Subscriptions.Count == 0) { _loop = null; return; }
            }

            int pollMs = 100;
            try
            {
                var snapshot = new ProcessSnapshot(DLLInjectionAPI.EnumerateProcesses());
                lock (Gate)
                {
                    if (Subscriptions.Count > 0) pollMs = Subscriptions.Min(item => item.PollMs);
                    foreach (var subscription in Subscriptions)
                    {
                        try { subscription.Callback(snapshot); }
                        catch (Exception ex)
                        {
                            ReboundLogger.WriteToLog("DLL injection monitor", "DLL scan failed.", LogMessageSeverity.Warning, ex);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog("DLL injection monitor", "Process scan failed.", LogMessageSeverity.Warning, ex);
            }
            Changed.WaitOne(pollMs);
        }
    }

    private sealed class Subscription(Action<ProcessSnapshot> callback, int pollMs) : IDisposable
    {
        internal Action<ProcessSnapshot> Callback { get; } = callback;
        internal int PollMs { get; } = pollMs;
        public void Dispose()
        {
            lock (Gate) { Subscriptions.Remove(this); Changed.Set(); }
        }
    }
}
