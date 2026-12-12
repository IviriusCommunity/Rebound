// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32;
using Rebound.Core.Native.Wrappers;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;
using HRESULT = TerraFX.Interop.Windows.HRESULT;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Core.SystemInformation.Software;

public enum WindowsActivationType
{
    Unlicensed,
    Activated,
    GracePeriod,
    NonGenuine,
    ExtendedGracePeriod,
    Unknown
}

public static class WindowsInformation
{
    /// <summary>
    /// Checks if the Server Shutdown Reason UI is enabled by reading the appropriate registry keys.
    /// </summary>
    /// <returns>
    /// A boolean indicating whether the Server Shutdown Reason UI is enabled. It first checks the policy key,
    /// and if not set, falls back to the general reliability key.
    /// </returns>
    public static bool IsServerShutdownUIEnabled()
    {
        const string policyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Reliability";
        const string fallbackKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Reliability";
        const string valueNamePolicy = "ShutdownReasonUI";
        const string valueNameFallback = "ShutdownReasonOn";

        int? policyValue = null;
        int? fallbackValue = null;

        using (var key = Registry.LocalMachine.OpenSubKey(policyKey))
            policyValue = key?.GetValue(valueNamePolicy) as int?;

        if (policyValue.HasValue)
            return policyValue.Value != 0;

        using (var key = Registry.LocalMachine.OpenSubKey(fallbackKey))
            fallbackValue = key?.GetValue(valueNameFallback) as int?;

        return fallbackValue.HasValue && fallbackValue.Value != 0;
    }

    /// <returns>
    /// The computer description as a string.
    /// </returns>
    public static string GetComputerDescription()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters");
        return key?.GetValue("srvcomment", "") as string ?? "";
    }

    /// <summary>
    /// Sets the computer description in the LanmanServer registry key.
    /// Requires elevation.
    /// </summary>
    public static void SetComputerDescription(string description)
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters",
            writable: true);
        key?.SetValue("srvcomment", description, RegistryValueKind.String);
    }

    // COM CLSIDs / IIDs
    // CLSID_WbemLocator = {4590F811-1D3A-11D0-891F-00AA004B2E24}
    static readonly Guid CLSID_WbemLocator = new("4590F811-1D3A-11D0-891F-00AA004B2E24");

    // HRESULT
    const int S_OK = 0;

    // WBEM flags (wbemcli.h)
    const int WBEM_FLAG_RETURN_IMMEDIATELY = 0x10;
    const int WBEM_FLAG_FORWARD_ONLY = 0x20;
    const uint WBEM_INFINITE = 0xFFFFFFFF;

    // RPC authentication constants (rpcdce.h)
    const uint RPC_C_AUTHN_WINNT = 10;
    const uint RPC_C_AUTHZ_NONE = 0;
    const uint RPC_C_AUTHN_LEVEL_CALL = 3;
    const uint RPC_C_IMP_LEVEL_IMPERSONATE = 3;

    // EOAC flags (objidlbase.h)
    const uint EOAC_NONE = 0x0;

    /// <summary>
    /// Gets the computer name of the current machine using Environment.MachineName, which retrieves the NetBIOS name of the local computer.
    /// </summary>
    /// <returns>
    /// A string representing the computer name. This is typically the hostname assigned to the machine, 
    /// and it may differ from the fully qualified domain name (FQDN) if the machine is part of a domain.
    /// </returns>
#pragma warning disable CA1024 // Use properties where appropriate
    public static string GetComputerName() => Environment.MachineName;
#pragma warning restore CA1024 // Use properties where appropriate

    /// <summary>
    /// Renames the computer using SetComputerNameExW. Requires elevation and a restart to take effect.
    /// </summary>
    /// <returns>True if successful.</returns>
    public static unsafe bool SetComputerName(string newName)
    {
        using StringPtr pName = newName;
        return SetComputerNameExW(COMPUTER_NAME_FORMAT.ComputerNamePhysicalNetBIOS, pName.GetChars()) != BOOL.FALSE;
    }

    /// <summary>
    /// Determines whether the specified computer name is valid according to defined criteria.
    /// </summary>
    /// <remarks>A valid computer name must be 1 to 15 characters long, cannot start or end with a hyphen, and
    /// may only contain ASCII letters, digits, and hyphens.</remarks>
    /// <param name="name">The name of the computer to validate. It must not be null, empty, or whitespace, and must adhere to specific
    /// formatting rules.</param>
    /// <returns>true if the computer name is valid; otherwise, false.</returns>
    public static bool IsValidComputerName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.Length > 15) return false;
        if (name.StartsWith('-') || name.EndsWith('-')) return false;
        return name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }

    /// <summary>
    /// Determines whether the specified computer description is valid based on its length.
    /// </summary>
    /// <param name="desc">The computer description to validate. The description must not exceed 48 characters in length.</param>
    /// <returns>true if the description is valid (48 characters or fewer); otherwise, false.</returns>
    public static bool IsValidComputerDescription(string desc)
    {
        return desc?.Length <= 255;
    }

    /// <summary>
    /// Retrieves the installation date of the current Windows operating system by reading the "InstallDate" 
    /// value from the registry key "SOFTWARE\Microsoft\Windows NT\CurrentVersion".
    /// </summary>
    /// <returns>
    /// A DateTime object representing the installation date of Windows. If the registry key or value is not found,
    /// it returns DateTime.MinValue.
    /// </returns>
    public static unsafe DateTime GetInstalledOnDate()
    {
        const string keyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        const string valueName = "InstallDate";

        using var key = Registry.LocalMachine.OpenSubKey(keyPath);
        if (key != null)
        {
            var installDateObj = key.GetValue(valueName);
            if (installDateObj is int installDateInt)
            {
                return DateTimeOffset.FromUnixTimeSeconds(unchecked((uint)installDateInt)).DateTime;
            }
            if (installDateObj is uint installDateUInt)
            {
                return DateTimeOffset.FromUnixTimeSeconds(installDateUInt).DateTime;
            }
            if (installDateObj is long installDateLong && installDateLong >= 0)
            {
                return DateTimeOffset.FromUnixTimeSeconds(installDateLong).DateTime;
            }
            return DateTime.MinValue;
        }
        else
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>
    /// Retrieves the system uptime by using Environment.TickCount64, which returns the number of 
    /// milliseconds that have elapsed since the system started.
    /// </summary>
    /// <returns>
    /// A TimeSpan object representing the duration of time that has passed since the system was last
    /// started. This value is derived from Environment.TickCount64,
    /// </returns>
    public static TimeSpan GetUptime()
        => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>
    /// Retrieves the current system locale by accessing CultureInfo.CurrentCulture.DisplayName, 
    /// which provides a human-readable name for the current culture settings of the system.
    /// </summary>
    /// <returns>
    /// A string representing the current system locale in a human-readable format (e.g., "English (United States)",
    /// "French (France)", etc.). This value reflects the culture settings of the operating system 
    /// and may influence how dates, times, numbers, and other culture-specific information are formatted and displayed.
    /// </returns>
#pragma warning disable CA1024 // Use properties where appropriate
    public static string GetLocale()
        => CultureInfo.CurrentCulture.DisplayName;
#pragma warning restore CA1024 // Use properties where appropriate

    /// <summary>
    /// Retrieves the local IP address of the machine by creating a UDP socket and connecting to a dummy IP address.
    /// </summary>
    /// <returns>
    /// A string representing the local IP address of the machine.
    /// </returns>
    public static string GetLocalIP()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up
                          && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback
                          && ni.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                .Where(addr => addr.Address.AddressFamily == AddressFamily.InterNetwork
                            && !IPAddress.IsLoopback(addr.Address)
                            && addr.IsDnsEligible)
                .OrderByDescending(addr => addr.PrefixOrigin == PrefixOrigin.Dhcp)
                .Select(addr => addr.Address.ToString())
                .FirstOrDefault() ?? "Unknown";
        }
        catch { return "Unknown"; }
    }

    /// <summary>
    /// Retrieves the Windows activation status by querying WMI for the "LicenseStatus" property of the "SoftwareLicensingProduct" class.
    /// </summary>
    /// <returns>
    /// A WindowsActivationType enum value indicating the activation status of the current Windows installation.
    /// </returns>
    public static unsafe WindowsActivationType GetWindowsActivationType()
    {
        HRESULT hr;
        WindowsActivationType result = WindowsActivationType.Unknown;

        var initHr = CoInitializeEx(null, (uint)COINIT.COINIT_MULTITHREADED);
        var shouldUninitialize = initHr == S.S_OK || initHr == S.S_FALSE;
        const int RPC_E_CHANGED_MODE_HR = unchecked((int)0x80010106);

        if (!shouldUninitialize && initHr != new HRESULT(RPC_E_CHANGED_MODE_HR))
            return WindowsActivationType.Unknown;

        ComPtr<IWbemLocator> pLocator = default;
        ComPtr<IWbemServices> pServices = default;
        ComPtr<IEnumWbemClassObject> pEnumerator = default;

        try
        {
            var clsid = CLSID_WbemLocator;
            var iid = IID.IID_IWbemLocator;

            hr = CoCreateInstance(
                &clsid,
                null,
                (uint)CLSCTX.CLSCTX_INPROC_SERVER,
                &iid,
                (void**)pLocator.GetAddressOf()
            );
            if (FAILED(hr) || pLocator.Get() is null)
                return WindowsActivationType.Unknown;

            using StringPtr pNamespace = new(@"ROOT\CIMV2", NativeStringEncoding.BStr);

            hr = pLocator.Get()->ConnectServer(
                pNamespace.GetChars(),
                null,
                null,
                null,
                0,
                null,
                null,
                pServices.GetAddressOf()
            );
            if (FAILED(hr) || pServices.Get() is null)
                return WindowsActivationType.Unknown;

            hr = CoSetProxyBlanket(
                (IUnknown*)pServices.Get(),
                RPC_C_AUTHN_WINNT,
                RPC_C_AUTHZ_NONE,
                null,
                RPC_C_AUTHN_LEVEL_CALL,
                RPC_C_IMP_LEVEL_IMPERSONATE,
                null,
                EOAC_NONE
            );
            if (FAILED(hr))
                return WindowsActivationType.Unknown;

            using StringPtr strQueryLanguage = new("WQL", NativeStringEncoding.BStr);
            using StringPtr strQuery = new("SELECT LicenseStatus FROM SoftwareLicensingProduct WHERE PartialProductKey IS NOT NULL", NativeStringEncoding.BStr);

            hr = pServices.Get()->ExecQuery(
                strQueryLanguage.GetChars(),
                strQuery.GetChars(),
                WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY,
                null,
                pEnumerator.GetAddressOf()
            );
            if (FAILED(hr) || pEnumerator.Get() is null)
                return WindowsActivationType.Unknown;

            IWbemClassObject* pObj = null;
            uint returned = 0;

            using StringPtr strLicenseStatus = "LicenseStatus";

            while (pEnumerator.Get()->Next(unchecked((int)WBEM_INFINITE), 1, &pObj, &returned) == S_OK && pObj is not null)
            {
                VARIANT vtStatus;
                VariantInit(&vtStatus);

                try
                {
                    var getHr = pObj->Get(strLicenseStatus.GetChars(), 0, &vtStatus, null, null);
                    if (FAILED(getHr) || vtStatus.vt == (ushort)VARENUM.VT_NULL || vtStatus.vt == (ushort)VARENUM.VT_EMPTY)
                        continue;

                    uint? status = vtStatus.vt switch
                    {
                        (ushort)VARENUM.VT_UI4 => vtStatus.Anonymous.Anonymous.Anonymous.uintVal,
                        (ushort)VARENUM.VT_I4 when vtStatus.Anonymous.Anonymous.Anonymous.intVal >= 0
                            => (uint)vtStatus.Anonymous.Anonymous.Anonymous.intVal,
                        (ushort)VARENUM.VT_BSTR when vtStatus.Anonymous.Anonymous.Anonymous.bstrVal != null &&
                            uint.TryParse(new string(vtStatus.Anonymous.Anonymous.Anonymous.bstrVal), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                            => parsed,
                        _ => null
                    };

                    if (status.HasValue)
                    {
                        result = status.Value switch
                        {
                            0 => WindowsActivationType.Unlicensed,
                            1 => WindowsActivationType.Activated,
                            2 => WindowsActivationType.GracePeriod,
                            3 => WindowsActivationType.NonGenuine,
                            4 => WindowsActivationType.ExtendedGracePeriod,
                            _ => WindowsActivationType.Unknown
                        };
                        break;
                    }
                }
                finally
                {
                    VariantClear(&vtStatus);
                    pObj->Release();
                    pObj = null;
                }
            }
        }
        finally
        {
            if (pEnumerator.Get() is not null) pEnumerator.Dispose();
            if (pServices.Get() is not null) pServices.Dispose();
            if (pLocator.Get() is not null) pLocator.Dispose();
            if (shouldUninitialize) CoUninitialize();
        }

        return result;
    }

    /// <summary>
    /// Retrieves the drive letter of the Windows installation by getting the system directory path and extracting the root drive from it.
    /// </summary>
    /// <returns>
    /// A string representing the drive letter of the Windows installation (e.g., "C:\"). If the system directory path cannot be determined, it defaults to "C:\".
    /// </returns>
    public static string GetWindowsInstallationDrivePath()
    {
        // Get the system directory path
        var systemPath = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        // Extract the drive letter
        var driveLetter = Path.GetPathRoot(systemPath);
        return driveLetter ??= "C:\\";
    }

    /// <summary>
    /// Gets the display name of the current Windows installation.
    /// </summary>
    /// <returns>Windows 10, Windows 11, or Windows Server.</returns>
    public static string GetOSDisplayName()
    {
        return GetOSName().Contains("10", StringComparison.InvariantCultureIgnoreCase) ?
            "Windows 10" :
            GetOSName().Contains("Server", StringComparison.InvariantCultureIgnoreCase) ?
            "Windows Server" :
            "Windows 11";
    }

    /// <summary>
    /// Gets the official name of the current Windows operating system.
    /// </summary>
    /// <returns>Windows 10 Home, Windows 11 Pro, etc.</returns>
    public static string GetOSName()
    {
        string regPath = $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

        using var key = Registry.LocalMachine.OpenSubKey(regPath);
        if (key != null)
        {
            var windowsVersionTitle = key.GetValue("ProductName")?.ToString();
            var isWindows11 = int.TryParse(
                key.GetValue("CurrentBuildNumber")?.ToString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var buildNumber) && buildNumber >= 22000;

            return isWindows11
                ? windowsVersionTitle?.Replace("10", "11", StringComparison.InvariantCultureIgnoreCase) ?? "Unknown"
                : windowsVersionTitle ?? "Unknown";
        }

        return "Unknown";
    }

    /// <summary>
    /// Retrieves the registered owner and organization of the Windows license from the registry. It reads the "RegisteredOwner" and "RegisteredOrganization" 
    /// values from the "SOFTWARE\Microsoft\Windows NT\CurrentVersion" registry key and combines them into a single string.
    /// </summary>
    /// <returns>
    /// A string containing the registered owner and organization of the Windows license, formatted as "Owner, Organization". If the organization is not specified, 
    /// it returns just the owner. If the registry keys are not found, it returns "UnknownLicenseHolders".
    /// </returns>
    public static string GetLicenseOwners()
    {
        // Open the registry key
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (key != null)
        {
            // Retrieve current username
            var owner = key.GetValue("RegisteredOwner", "Unknown") as string;
            var owner2 = key.GetValue("RegisteredOrganization", "") as string;

            return owner + (string.IsNullOrEmpty(owner2) ? string.Empty : (", " + owner2));
        }
        return "UnknownLicenseHolders";
    }

    /// <summary>
    /// Retrieves the current Windows version, in detail.
    /// </summary>
    /// <returns>
    /// 25H2 (26200.7840) and similar.
    /// </returns>
    public static string GetDetailedWindowsVersion()
    {
        return $"{GetDisplayVersion()} ({GetCurrentBuildNumber()}.{GetUBR()})";
    }

    /// <summary>
    /// Gets the current Windows display version.
    /// </summary>
    /// <returns>24H2, 25H2, etc.</returns>
    public static string GetDisplayVersion()
    {
        // Open the registry key
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (key != null)
        {
            return key.GetValue("DisplayVersion", "Unknown").ToString()!;
        }
        return "Unknown";
    }

    /// <summary>
    /// Retrieves the current build number of the Windows operating system by reading the "CurrentBuildNumber" value from the 
    /// registry key "SOFTWARE\Microsoft\Windows NT\CurrentVersion".
    /// </summary>
    /// <returns>
    /// A string representing the current build number of Windows. If the registry key or value is not found, it returns "Unknown".
    /// </returns>
    public static string GetCurrentBuildNumber()
    {
        // Open the registry key
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (key != null)
        {
            return key.GetValue("CurrentBuildNumber", "Unknown").ToString()!;
        }
        return "Unknown";
    }

    /// <summary>
    /// Retrieves the Update Build Revision (UBR) number of the current Windows installation by reading the "UBR" value from the registry key
    /// </summary>
    /// <returns>
    /// A string representing the UBR number. If the registry key or value is not found, it returns "Unknown".
    /// </returns>
    public static string GetUBR()
    {
        // Open the registry key
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (key != null)
        {
            return key.GetValue("UBR", "Unknown").ToString()!;
        }
        return "Unknown";
    }
}
