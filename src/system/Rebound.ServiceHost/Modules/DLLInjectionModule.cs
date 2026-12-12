// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core;
using Rebound.Core.DLLInjection;
using Rebound.Core.IPC;
using Rebound.Core.Storage;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Rebound.ServiceHost.Modules;

internal sealed class DLLInjectionModule : IDisposable
{
    private readonly string _cloneDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rebound", "Temp");
    private readonly PipeHost _pipe = new("REBOUND_DLL_INJECTION", AccessLevel.Everyone);
    private DllDirectoryMonitor? _monitor;
    private int _disposed;

    private static bool IsReparsePoint(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return false;

        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _monitor is not null) return;
        DLLInjectionAPI.TryEnableSeDebugPrivilege(out _);

        if (IsReparsePoint(Variables.ReboundInjectedDLLsFolder) || IsReparsePoint(_cloneDirectory))
        {
            ReboundLogger.WriteToLog(
                "DLL injection",
                "Refusing to initialize DLL injection because a target directory is a reparse point.",
                LogMessageSeverity.Error);
            return;
        }

        DirectoryEx.EnsureProtectedDirectory(Variables.ReboundInjectedDLLsFolder);
        DirectoryEx.EnsureProtectedDirectory(_cloneDirectory);

        // Revoke stale generations before trying to remove their mapped images.
        foreach (string lease in Directory.EnumerateFiles(_cloneDirectory, "*.dll.active"))
        {
            try { File.Delete(lease); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        foreach (string clone in Directory.EnumerateFiles(_cloneDirectory, "Rebound.Forge.Hooks.*.dll"))
        {
            try { File.Delete(clone); }
            catch (IOException) { } // Old hooks can still be draining callbacks.
            catch (UnauthorizedAccessException) { }
        }

        if (!IsReparsePoint(Variables.ReboundLibsFolder))
        {
            foreach (string architecture in new[] { "x64", "ARM64" })
            {
                string name = $"minhook-detours.{architecture}.Release.dll";
                string source = Path.Combine(Variables.ReboundLibsFolder, name);
                if (!File.Exists(source) || IsReparsePoint(source))
                    continue;

                string destination = Path.Combine(_cloneDirectory, name);
                try
                {
                    if (!File.Exists(destination) ||
                        !SHA256.HashData(File.ReadAllBytes(source)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(destination))))
                        File.Copy(source, destination, true);
                }
                catch (Exception ex)
                {
                    ReboundLogger.WriteToLog(
                        "DLL injection",
                        $"Could not clone runtime library '{name}'.",
                        LogMessageSeverity.Warning,
                        ex);
                }
            }
        }

        InjectionControllerContext.Write(_cloneDirectory);
        _ = StartPipeAsync();
        _monitor = new DllDirectoryMonitor(Variables.ReboundInjectedDLLsFolder, _cloneDirectory,
            (path, metadata) =>
            {
                var injector = new DLLInjector(path);
                foreach (string process in metadata.TargetProcesses) injector.TargetProcesses.Add(process);
                foreach (string process in metadata.ExcludedProcesses) injector.ExcludedProcesses.Add(process);
                try { injector.StartInjection(); return injector; }
                catch { injector.Dispose(); throw; }
            }, fileName => _pipe.Broadcast("UNINJECT " + fileName
                .Replace(".x64", "", StringComparison.OrdinalIgnoreCase)
                .Replace(".ARM64", "", StringComparison.OrdinalIgnoreCase)));
    }

    private async Task StartPipeAsync()
    {
        try { await _pipe.StartAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog("DLL injection", "Pipe server failed.", LogMessageSeverity.Error, ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _monitor?.Dispose();
        _monitor = null;
        _pipe.Dispose();
    }
}
