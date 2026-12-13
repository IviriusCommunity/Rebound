// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;

namespace Rebound.Core.Settings;

public sealed class SettingsListener : IDisposable
{
    private const int DebounceDelayMs = 100;

    public event EventHandler<SettingChangedEventArgs>? SettingChanged;

    private readonly FileSystemWatcher _watcher;
    private readonly Timer _debounceTimer;
    private readonly Lock _timerLock = new();
    private readonly ConcurrentDictionary<string, SettingChangedEventArgs> _pendingEvents = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public SettingsListener()
    {
        var basePath = Variables.ReboundDataFolder;

        if (!Directory.Exists(basePath))
            Directory.CreateDirectory(basePath);

        _debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);

        _watcher = new FileSystemWatcher(basePath)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
            Filter = "*.xml",
            IncludeSubdirectories = false,
        };

        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Deleted += OnFileEvent;
        _watcher.Renamed += OnFileRenamed;
        _watcher.Error += OnWatcherError;
        _watcher.EnableRaisingEvents = true;
    }

    private void QueueNotification(string name, string fullPath)
    {
        SettingsManager.InvalidateCache(name);

        if (Volatile.Read(ref _disposed) != 0)
            return;

        _pendingEvents[name] = new SettingChangedEventArgs(name, fullPath);

        lock (_timerLock)
        {
            if (_disposed == 0)
            {
                _debounceTimer.Change(DebounceDelayMs, Timeout.Infinite);
            }
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        foreach (var key in _pendingEvents.Keys)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (_pendingEvents.TryRemove(key, out var args))
            {
                SettingsManager.InvalidateCache(args.Name);
                SettingChanged?.Invoke(this, args);
            }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
        => QueueNotification(e.Name ?? string.Empty, e.FullPath);

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        SettingsManager.InvalidateCache(e.OldName);
        QueueNotification(e.Name ?? string.Empty, e.FullPath);
    }

    private static void OnWatcherError(object sender, ErrorEventArgs e)
        => SettingsManager.InvalidateCache(null);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _watcher.EnableRaisingEvents = false;
        _watcher.Changed -= OnFileEvent;
        _watcher.Created -= OnFileEvent;
        _watcher.Deleted -= OnFileEvent;
        _watcher.Renamed -= OnFileRenamed;
        _watcher.Error -= OnWatcherError;
        _watcher.Dispose();

        lock (_timerLock)
        {
            _debounceTimer.Dispose();
        }

        _pendingEvents.Clear();
    }
}

public class SettingChangedEventArgs(string name, string value) : EventArgs
{
    public string Name { get; } = name;
    public string Value { get; } = value;
}