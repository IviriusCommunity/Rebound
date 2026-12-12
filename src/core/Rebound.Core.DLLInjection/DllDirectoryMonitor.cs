// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core.DLLInjection.Structure;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Rebound.Core.DLLInjection;

/// <summary>Publishes the controller identity beside protected injection clones.</summary>
public static class InjectionControllerContext
{
    public const string FileName = "rebound-controller";

    public static void Write(string directory)
    {
        using var process = Process.GetCurrentProcess();
        string temporary = Path.Combine(directory, $".controller-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, string.Create(CultureInfo.InvariantCulture,
                $"{process.Id} {process.StartTime.ToFileTimeUtc()}\n"), Encoding.ASCII);
            File.Move(temporary, Path.Combine(directory, FileName), true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

/// <summary>Coalesces DLL/metadata writes and owns one active clone per original DLL.</summary>
public sealed class DllDirectoryMonitor : IDisposable
{
    private sealed record Generation(string ClonePath, string Fingerprint, IDisposable Injector);

    private readonly string _sourceDirectory;
    private readonly string _cloneDirectory;
    private readonly Func<string, DllMeta, IDisposable> _start;
    private readonly Action<string> _removed;
    private readonly Dictionary<string, Generation> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<string> _changes = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly CancellationTokenSource _cancellation = new();
    private readonly FileSystemWatcher _watcher;
    private readonly Task _worker;
    private int _disposed;

    public DllDirectoryMonitor(string sourceDirectory, string cloneDirectory,
        Func<string, DllMeta, IDisposable> start, Action<string> removed)
    {
        _sourceDirectory = Path.GetFullPath(sourceDirectory);
        _cloneDirectory = Path.GetFullPath(cloneDirectory);
        _start = start;
        _removed = removed;
        _watcher = new FileSystemWatcher(_sourceDirectory)
        {
            Filter = "*", IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        _watcher.Created += (_, e) => Queue(e.FullPath);
        _watcher.Changed += (_, e) => Queue(e.FullPath);
        _watcher.Deleted += (_, e) => Queue(e.FullPath);
        _watcher.Renamed += (_, e) => { Queue(e.OldFullPath); Queue(e.FullPath); };
        _watcher.Error += (_, _) => _changes.Writer.TryWrite(string.Empty);
        _worker = Task.Run(RunAsync);
        _watcher.EnableRaisingEvents = true;
        _changes.Writer.TryWrite(string.Empty); // Subscribe before reconciling the initial files.
    }

    private void Queue(string path)
    {
        string extension = Path.GetExtension(path);
        if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".dllmeta", StringComparison.OrdinalIgnoreCase)) return;
        if (!string.Equals(Path.GetDirectoryName(path), _sourceDirectory, StringComparison.OrdinalIgnoreCase)) return;
        _changes.Writer.TryWrite(Path.ChangeExtension(path, ".dll"));
    }

    private void Drain(HashSet<string> paths)
    {
        while (_changes.Reader.TryRead(out string? path))
        {
            if (path.Length != 0) paths.Add(path);
            else
            {
                paths.UnionWith(_active.Keys);
                paths.UnionWith(Directory.EnumerateFiles(_sourceDirectory, "*.dll"));
            }
        }
    }

    private async Task RunAsync()
    {
        var token = _cancellation.Token;
        try
        {
            while (await _changes.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Drain(paths);
                long started = System.Environment.TickCount64;
                do
                {
                    await Task.Delay(200, token).ConfigureAwait(false);
                    if (!_changes.Reader.TryPeek(out _)) break;
                    Drain(paths);
                } while (System.Environment.TickCount64 - started < 5000);

                foreach (string path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        for (int attempt = 0; ; attempt++)
                        {
                            try { await ReconcileAsync(path, token).ConfigureAwait(false); break; }
                            catch (IOException) when (attempt < 9)
                            {
                                await Task.Delay(300, token).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (IOException ex)
                    {
                        ReboundLogger.WriteToLog("DLL injection", $"Could not reconcile {path}.", LogMessageSeverity.Warning, ex);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ReboundLogger.WriteToLog("DLL injection", $"Could not reconcile {path}.", LogMessageSeverity.Error, ex);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            foreach (string path in _active.Keys.ToArray())
            {
                try { await RemoveAsync(path).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    ReboundLogger.WriteToLog("DLL injection", $"Could not release {path} during shutdown.", LogMessageSeverity.Error, ex);
                }
            }
        }
    }

    private async Task ReconcileAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) { await RemoveAsync(path).ConfigureAwait(false); return; }
        string metaPath = Path.ChangeExtension(path, ".dllmeta");
        if (!File.Exists(metaPath)) { await RemoveAsync(path).ConfigureAwait(false); return; }
        byte[] contents = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        byte[] metadata = await File.ReadAllBytesAsync(metaPath, token).ConfigureAwait(false);
        var meta = DllMeta.TryParse(Encoding.UTF8.GetString(metadata).TrimStart('\uFEFF'));
        if (meta is null)
        {
            await RemoveAsync(path).ConfigureAwait(false);
            ReboundLogger.WriteToLog("DLL injection", $"Invalid metadata: {metaPath}.", LogMessageSeverity.Warning);
            return;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes(contents.LongLength));
        hash.AppendData(contents);
        hash.AppendData(metadata);
        string fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        if (_active.TryGetValue(path, out var existing) && existing.Fingerprint == fingerprint) return;

        await RemoveAsync(path).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        string clone = Path.Combine(_cloneDirectory, $"{Path.GetFileNameWithoutExtension(path)}_{Guid.NewGuid():N}.dll");
        try
        {
            await File.WriteAllBytesAsync(clone, contents, token).ConfigureAwait(false);
            // The native coordinator checks this lease before installing hooks and watches its removal.
            File.WriteAllBytes(clone + ".active", []);
            _active.Add(path, new Generation(clone, fingerprint, _start(clone, meta)));
        }
        catch
        {
            File.Delete(clone + ".active");
            await DeleteCloneAsync(clone).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RemoveAsync(string path)
    {
        if (!_active.TryGetValue(path, out var generation)) return;
        // Revoke first, including for a remote load which completes after its timeout.
        // Keep ownership on failure so reconciliation can retry, but always stop the monitor.
        try { File.Delete(generation.ClonePath + ".active"); }
        finally
        {
            try { generation.Injector.Dispose(); }
            finally
            {
                try { _removed(Path.GetFileName(path)); }
                catch (Exception ex) { ReboundLogger.WriteToLog("DLL injection", "Uninject notification failed.", LogMessageSeverity.Warning, ex); }
            }
        }
        _active.Remove(path);
        await DeleteCloneAsync(generation.ClonePath).ConfigureAwait(false);
    }

    private static async Task DeleteCloneAsync(string path)
    {
        long started = System.Environment.TickCount64;
        while (true)
        {
            try { File.Delete(path); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (System.Environment.TickCount64 - started >= 3000)
                {
                    ReboundLogger.WriteToLog("DLL injection", $"Clone is still in use: {path}.", LogMessageSeverity.Warning, ex);
                    return; // Retain a mapped image; startup cleanup can remove it later.
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _watcher.Dispose();
        _changes.Writer.TryComplete();
        _cancellation.Cancel();
        try { _worker.GetAwaiter().GetResult(); }
        finally { _cancellation.Dispose(); }
    }
}
