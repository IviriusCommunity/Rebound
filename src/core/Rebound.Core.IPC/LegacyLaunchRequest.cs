// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Text;

namespace Rebound.Core.IPC;

public sealed record LegacyLaunchRequest(string ExecutablePath, string Arguments)
{
    private static readonly string[] AllowedExecutables =
    [
        "winver.exe", "cleanmgr.exe", "control.exe", "rundll32.exe",
        "msconfig.exe", "SystemPropertiesAdvanced.exe",
        "SystemPropertiesComputerName.exe", "SystemPropertiesHardware.exe",
        "SystemPropertiesPerformance.exe", "dxcpl.exe", "dxdiag.exe",
        "dccw.exe", "cttune.exe", "useraccountcontrolsettings.exe"
    ];

    public static bool TryParse(string message, out LegacyLaunchRequest? request)
    {
        ArgumentNullException.ThrowIfNull(message);
        request = null;
        if (!message.StartsWith("LAUNCH:", StringComparison.OrdinalIgnoreCase))
            return false;

        string[] parts = message[7..].Split(@"\lnbrk\", 2, StringSplitOptions.None);
        try
        {
            string arguments = parts.Length == 2
                ? new UTF8Encoding(false, true).GetString(Convert.FromBase64String(parts[1]))
                : string.Empty;
            return TryCreate(parts[0], arguments, out request);
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            return false;
        }
    }

    public static bool TryCreate(string target, string arguments, out LegacyLaunchRequest? request)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(arguments);
        request = null;
        string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);

        // Preserve the Control Panel's Windows Tools shortcut without invoking
        // a shell association or searching the service's working directory.
        if (target.Equals("admintools", StringComparison.OrdinalIgnoreCase))
        {
            if (arguments.Length != 0)
                return false;
            target = "control.exe";
            arguments = "/name Microsoft.AdministrativeTools";
        }

        foreach (string name in AllowedExecutables)
        {
            string fullPath = Path.Combine(systemDirectory, name);
            if (!target.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                !target.Equals(fullPath, StringComparison.OrdinalIgnoreCase))
                continue;

            if (name.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) &&
                !arguments.Trim().Equals("sysdm.cpl,EditEnvironmentVariables", StringComparison.OrdinalIgnoreCase))
                return false;

            if (arguments.Contains('\0', StringComparison.Ordinal) || fullPath.Length + arguments.Length + 4 > 32767)
                return false;
            request = new(fullPath, arguments);
            return true;
        }
        return false;
    }
}
