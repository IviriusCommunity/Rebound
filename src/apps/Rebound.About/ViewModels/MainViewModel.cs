// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using Rebound.Core.Settings;
using Rebound.Core.SystemInformation.Hardware;
using Rebound.Core.SystemInformation.Software;
using Rebound.Core.UI.Localizer;
using System;

namespace Rebound.About.ViewModels;

internal sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private static readonly string LoadingText = LocalizedResource.GetLocalizedString("Loading");

    public readonly SettingsListener _listener;

    public readonly LiveHardwareFeed _liveHardwareFeed;

    private bool _disposed;

    [ObservableProperty] public partial bool IsReboundInstalled { get; set; }

    [ObservableProperty] public partial string ReboundText { get; set; } = LoadingText;

    [ObservableProperty] public partial bool ShowCustomBranding { get; set; } = false;

    [ObservableProperty] public partial bool EnableLegacyLaunch { get; set; } = true;

    public MainViewModel()
    {
        UpdateSettings();
        _listener = new SettingsListener();
        _liveHardwareFeed = new LiveHardwareFeed();
    }

    // Hardware information
    [ObservableProperty] public partial int CpuUsage { get; set; } = 0;
    [ObservableProperty] public partial string CpuName { get; set; } = LoadingText;
    [ObservableProperty] public partial string CpuArchitecture { get; set; } = LoadingText;

    [ObservableProperty] public partial string GpuName { get; set; } = LoadingText;
    [ObservableProperty] public partial int GpuUsage { get; set; } = 0;

    [ObservableProperty] public partial long InstalledRam { get; set; } = 0;
    [ObservableProperty] public partial long UsableRam { get; set; } = 0;
    [ObservableProperty] public partial int RamUsage { get; set; } = 0;

    [ObservableProperty] public partial long PagefileSize { get; set; } = 0;

    [ObservableProperty] public partial string DisplayResolution { get; set; } = LoadingText;
    [ObservableProperty] public partial string DisplayRefreshRate { get; set; } = LoadingText;

    [ObservableProperty] public partial double WindowsOccupiedSpace { get; set; } = 0;
    [ObservableProperty] public partial double TotalOccupiedSpace { get; set; } = 0;
    [ObservableProperty] public partial string WindowsOccupiedSpaceString { get; set; } = LoadingText;
    [ObservableProperty] public partial string TotalOccupiedSpaceString { get; set; } = LoadingText;

    [ObservableProperty] public partial string DeviceManufacturer { get; set; } = LoadingText;
    [ObservableProperty] public partial string DeviceModel { get; set; } = LoadingText;
    [ObservableProperty] public partial string MotherboardModel { get; set; } = LoadingText;
    [ObservableProperty] public partial string Uptime { get; set; } = LoadingText;

    // Software information
    [ObservableProperty] public partial string WindowsActivationInfo { get; set; } = LoadingText;
    [ObservableProperty] public partial string OSDisplayName { get; set; } = LoadingText;
    [ObservableProperty] public partial string DetailedWindowsVersion { get; set; } = LoadingText;
    [ObservableProperty] public partial string OSName { get; set; } = LoadingText;
    [ObservableProperty] public partial string InstalledOnDate { get; set; } = LoadingText;
    [ObservableProperty] public partial string ComputerName { get; set; } = LoadingText;
    [ObservableProperty] public partial string Locale { get; set; } = LoadingText;
    [ObservableProperty] public partial string LocalIP { get; set; } = LoadingText;
    [ObservableProperty] public partial string Scale { get; set; } = LoadingText;

    // User information
    [ObservableProperty] public partial string GreetingsMessage { get; set; } = LoadingText;
    [ObservableProperty] public partial bool IsAdmin { get; set; } = false;
    [ObservableProperty] public partial bool IsMicrosoftAccount { get; set; } = false;
    [ObservableProperty] public partial string LegalInfo { get; set; } = LoadingText;
    [ObservableProperty] public partial string LicenseOwners { get; set; } = LoadingText;
    [ObservableProperty] public partial string PasswordExpiryDate { get; set; } = LoadingText;

    // App settings
    [ObservableProperty] public partial bool IsSidebarOn { get; set; }
    [ObservableProperty] public partial bool IsReboundOn { get; set; }
    [ObservableProperty] public partial bool ShowHelloUser { get; set; }
    [ObservableProperty] public partial bool ShowBlurAndGlow { get; set; }
    [ObservableProperty] public partial bool ShowTabs { get; set; }
    [ObservableProperty] public partial bool ShowActivationInfo { get; set; }
    [ObservableProperty] public partial bool ShowExpandedView { get; set; }

    public void UpdateSettings()
    {
        IsSidebarOn = SettingsManager.GetValue("IsSidebarOn", "winver", true);
        IsReboundOn = SettingsManager.GetValue("IsReboundOn", "winver", true);
        ShowBlurAndGlow = SettingsManager.GetValue("ShowBlurAndGlow", "rebound", true);
        ShowHelloUser = SettingsManager.GetValue("ShowHelloUser", "winver", true);
        ShowTabs = SettingsManager.GetValue("ShowTabs", "winver", true);
        ShowActivationInfo = SettingsManager.GetValue("ShowActivationInfo", "winver", true);
        EnableLegacyLaunch = SettingsManager.GetValue("EnableLegacyLaunch", "rebound", true);
    }

    // Init

    public void InitializePrimarySoftware()
    {
        OSDisplayName = LocalizeSystemValue(WindowsInformation.GetOSDisplayName());
        DetailedWindowsVersion = LocalizedResource.GetLocalizedStringFromTemplate("DetailedWindowsVersionFormat",
            LocalizeSystemValue(WindowsInformation.GetDisplayVersion()),
            LocalizeSystemValue(WindowsInformation.GetCurrentBuildNumber()),
            LocalizeSystemValue(WindowsInformation.GetUBR()));
        OSName = LocalizeSystemValue(WindowsInformation.GetOSName());
        ComputerName = WindowsInformation.GetComputerName();
        ReboundText = IsReboundInstalled
            ? LocalizedResource.GetLocalizedString("ReboundInstalledText")
            : LocalizedResource.GetLocalizedString("ReboundNotInstalledText");
        InstalledOnDate = WindowsInformation.GetInstalledOnDate().ToString((IFormatProvider?)null);
    }

    public void InitializePrimaryHardware()
    {
        InstalledRam = RAM.GetInstalledRam();
        UsableRam = RAM.GetUsableRam();
        CpuName = LocalizeSystemValue(CPU.GetName());
        GpuName = LocalizeSystemValue(GPU.GetName());
    }

    public void InitializePrimaryUser()
    {
        GreetingsMessage = LocalizedResource.GetLocalizedStringFromTemplate("HelloUser", UserInformation.GetDisplayName());
        IsAdmin = UserInformation.IsAdmin();
        LegalInfo = LocalizedResource.GetLocalizedStringFromTemplate("LegalInfo", OSName);
    }

    // The system-information APIs return these sentinel values in English.
    internal static string LocalizeSystemValue(string value) => value switch
    {
        "Unknown" => LocalizedResource.GetLocalizedString("Unknown"),
        "UnknownLicenseHolders" => LocalizedResource.GetLocalizedString("UnknownLicenseHolders"),
        "Never" => LocalizedResource.GetLocalizedString("Never"),
        "Something went wrong." => LocalizedResource.GetLocalizedString("InformationUnavailable"),
        _ => value
    };

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _liveHardwareFeed.Dispose();
        _listener.Dispose();
    }
}
