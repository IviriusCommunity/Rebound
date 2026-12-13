// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Diagnostics;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Forge.Engines;

public static class ServiceHostEngine
{
    private const string ServiceHostProcessName = "Rebound.ServiceHost";
    private const string ServiceHostPackageFamilyName = "Rebound.ServiceHost_rcz2tbwv5qzb8";

    private static bool IsServiceHostRunningInCurrentSession(out Process? runningProcess)
    {
        runningProcess = null;
        int currentSessionId;
        using (var current = Process.GetCurrentProcess())
            currentSessionId = current.SessionId;

        var processes = Process.GetProcessesByName(ServiceHostProcessName);
        foreach (var proc in processes)
        {
            try
            {
                if (runningProcess is null && proc.SessionId == currentSessionId)
                {
                    runningProcess = proc;
                    continue;
                }
            }
            catch
            {
            }
            proc.Dispose();
        }
        return runningProcess is not null;
    }

    /// <summary>
    /// Periodically checks if Rebound Service Host is alive and launches it if not.
    /// </summary>
    public static void StartWatchdog()
    {
        while (true)
        {
            if (IsServiceHostRunningInCurrentSession(out var running))
            {
                using (running)
                {
                    try
                    {
                        running!.WaitForExit(5000);
                    }
                    catch
                    {
                        Thread.Sleep(2000);
                    }
                }
            }
            else
            {
                try
                {
                    ApplicationLaunchEngine.LaunchApp(ServiceHostPackageFamilyName);
                }
                catch
                {
                }
                Thread.Sleep(2000);
            }
        }
    }

    /// <summary>
    /// Attempts to launch Rebound Service Host.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if Rebound Service Host has been launched successfully. Otherwise <see langword="false"/>.
    /// </returns>
    public static bool StartServiceHost()
    {
        if (IsServiceHostRunningInCurrentSession(out var running))
        {
            running?.Dispose();
            return true;
        }

        try
        {
            ApplicationLaunchEngine.LaunchApp(ServiceHostPackageFamilyName);
            return true;
        }
        catch
        {
            return false;
        }
    }
}