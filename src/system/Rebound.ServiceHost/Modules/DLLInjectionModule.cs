// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core;
using Rebound.Core.DLLInjection;
using Rebound.Core.IPC;
using Rebound.Core.Storage;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Rebound.ServiceHost.Modules;

internal sealed class DLLInjectionModule : IDisposable
{
    private readonly string _cloneDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rebound", "Temp");
    private readonly PipeHost _pipe = new("REBOUND_DLL_INJECTION", AccessLevel.Everyone);
    private DllDirectoryMonitor? _monitor;

    public void Start()
    {
        if (_monitor is not null) return;
        DLLInjectionAPI.TryEnableSeDebugPrivilege(out _);
        DirectoryEx.EnsureProtectedDirectory(Variables.ReboundInjectedDLLsFolder);
        DirectoryEx.EnsureProtectedDirectory(_cloneDirectory);

        // Revoke stale generations before trying to remove their mapped images.
        foreach (string lease in Directory.EnumerateFiles(_cloneDirectory, "*.dll.active"))
            File.Delete(lease);
        foreach (string clone in Directory.EnumerateFiles(_cloneDirectory, "Rebound.Forge.Hooks.*.dll"))
        {
            try { File.Delete(clone); }
            catch (IOException) { } // Old hooks can still be draining callbacks.
            catch (UnauthorizedAccessException) { }
        }

        foreach (string architecture in new[] { "x64", "ARM64" })
        {
            string name = $"minhook-detours.{architecture}.Release.dll";
            string source = Path.Combine(Variables.ReboundLibsFolder, name);
            string destination = Path.Combine(_cloneDirectory, name);
            if (!File.Exists(destination) ||
                !SHA256.HashData(File.ReadAllBytes(source)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(destination))))
                File.Copy(source, destination, true);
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
        _monitor?.Dispose();
        _monitor = null;
        _pipe.Dispose();
    }
}
