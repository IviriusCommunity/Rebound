// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Diagnostics;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Forge;

public static class LegacyReboundRemover
{
    private static readonly string[] ProcessesToKill = new[]
    {
        "Rebound.Shell",
        "Rebound.ServiceHost",
        "Rebound.Hub",
        "Rebound.DiskCleanup",
        "Rebound.UserAccountControlSettings",
        "Rebound.About"
    };

    public static bool OldReboundExists()
        => Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ReboundHub"));

    public static void DeleteOldRebound()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var reboundDir = Path.Combine(programFiles, "Rebound");
        var reboundHubDir = Path.Combine(programFiles, "ReboundHub");
        var hasLegacyPrograms = Directory.Exists(reboundDir) || Directory.Exists(reboundHubDir);

        KillProcesses();

        TryDeleteDirectory(reboundDir);
        TryDeleteDirectory(reboundHubDir);
        TryDeleteDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Rebound"));
        TryDeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Rebound Hub.lnk"));

        if (hasLegacyPrograms)
            DeleteImageFileExecutionOptions();
    }

    private static void DeleteImageFileExecutionOptions()
    {
        string[] executables =
        [
            "charmap.exe",
            "control.exe",
            "useraccountcontrolsettings.exe",
            "winver.exe",
            "cleanmgr.exe"
        ];

        const string registryPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";

        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(registryPath, writable: true);

        if (key is null)
            return;

        foreach (var executable in executables)
        {
            try
            {
                key.DeleteSubKeyTree(executable, throwOnMissingSubKey: false);
            }
            catch { }
        }
    }

    private static void KillProcesses()
    {
        int currentPid = Environment.ProcessId;
        foreach (var processName in ProcessesToKill)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                continue;
            }

            foreach (var proc in processes)
            {
                using (proc)
                {
                    try
                    {
                        if (proc.Id == currentPid)
                            continue;
                        // Both packaged Hub editions share the executable name with the old unpackaged Hub.
                        if (processName == "Rebound.Hub")
                        {
                            var executable = proc.MainModule?.FileName;
                            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                            if (executable is null ||
                                !(executable.StartsWith(Path.Combine(programFiles, "Rebound") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                                  executable.StartsWith(Path.Combine(programFiles, "ReboundHub") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                                continue;
                        }
                        proc.Kill(true);
                        proc.WaitForExit(5000);
                    }
                    catch { }
                }
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {

        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {

        }
    }
}