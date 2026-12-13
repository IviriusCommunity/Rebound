// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Common;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rebound.About.ViewModels;
using Rebound.Core;
using Rebound.Core.Settings;
using Rebound.Core.SystemInformation.Hardware;
using Rebound.Core.SystemInformation.Software;
using Rebound.Core.Threading;
using Rebound.Core.UI.Localizer;
using Rebound.Forge.Engines;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using WinUIEx;

#pragma warning disable CA1031

namespace Rebound.About.Views;

internal sealed partial class MainPage : Page
{
    [GeneratedDependencyProperty(DefaultValue = InfoBarSeverity.Informational)] public partial InfoBarSeverity WindowsActivationSeverity { get; set; }

    [GeneratedDependencyProperty(DefaultValue = "ms-appx:///")] public partial string? UserPicturePath { get; set; }

    [GeneratedDependencyProperty(DefaultValue = "ms-appx:///")] public partial string? WallpaperPath { get; set; }

    [GeneratedDependencyProperty(DefaultValue = "ms-appx:///")] public partial string? CustomLogoPath { get; set; }

    private MainViewModel ViewModel { get; } = new();

    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

    private bool _loaded;
    private bool _disposed;

    public MainPage()
    {
        InitializeComponent();
        SizeChanged += (s, e) => { UpdateSize(e.NewSize); };
        UpdateSize(new(ActualWidth, ActualHeight));
        Loaded += MainPage_Loaded;
        Unloaded += MainPage_Unloaded;
    }

    private async void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainPage_Loaded;

        if (App.MainWindow != null)
        {
            App.MainWindow.Closed += MainWindow_Closed;
        }

        // This needs a STA thread for some reason (Shell COM moment)
        var (wallpaper, userPicture) = await STAThread.RunOnSTAThread(() =>
        {
            string w = string.Empty, u = string.Empty;
            try { w = UserInformation.GetWallpaperPath()!; } catch { }
            try { u = UserInformation.GetUserPicturePath(); } catch { }
            return (w, u);
        }).ConfigureAwait(true);

        if (_disposed)
            return;

        if (wallpaper != null) WallpaperPath = wallpaper;
        UserPicturePath = userPicture;

        ViewModel.IsReboundInstalled = await ReboundPresenceEngine.IsReboundInstalledAsync().ConfigureAwait(true);

        if (_disposed)
            return;

        // Fast init - these are probably cheap, keep on UI thread
        ViewModel.InitializePrimarySoftware();
        ViewModel.InitializePrimaryHardware();
        ViewModel.InitializePrimaryUser();

        // All heavy work off UI thread
        _ = LoadDeferredAsync();

        _loaded = true;
        ViewModel._liveHardwareFeed.OnUpdate += LiveHardwareFeed_OnUpdate;
        UpdateHardwareFeedState();

        ViewModel._listener.SettingChanged += Listener_SettingChanged;

        UpdateCustomBranding();
    }

    private void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        Unloaded -= MainPage_Unloaded;
        CleanupResources();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
        => CleanupResources();

    private void CleanupResources()
    {
        if (_disposed)
            return;

        _disposed = true;
        ViewModel._liveHardwareFeed.OnUpdate -= LiveHardwareFeed_OnUpdate;
        ViewModel._listener.SettingChanged -= Listener_SettingChanged;

        if (App.MainWindow != null)
        {
            App.MainWindow.Closed -= MainWindow_Closed;
        }

        ViewModel.Dispose();
    }

    private void Listener_SettingChanged(object? sender, SettingChangedEventArgs e)
    {
        if (_disposed)
            return;

        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed)
                return;

            ViewModel.UpdateSettings();
            UpdateCustomBranding();
        });
    }

    private void UpdateHardwareFeedState()
    {
        if (_disposed || !_loaded)
            return;

        if (ViewModel.ShowExpandedView)
            ViewModel._liveHardwareFeed.Start();
        else
            ViewModel._liveHardwareFeed.Stop();
    }

    private void UpdateCustomBranding()
    {
        if (SettingsManager.GetValue<string?>("CustomBrandingPath", "rebound") is string path && !string.IsNullOrWhiteSpace(path))
        {
            CustomLogoPath = path;
            ViewModel.ShowCustomBranding = true;
        }
        else
        {
            CustomLogoPath = "ms-appx:///Assets/AboutWindows.ico";
            ViewModel.ShowCustomBranding = false;
        }
    }

    private static T SafeProbe<T>(Func<T> probe, T fallback)
    {
        try
        {
            return probe();
        }
        catch
        {
            return fallback;
        }
    }

    private async Task LoadDeferredAsync()
    {
        try
        {
            var unknownText = LocalizedResource.GetLocalizedString("Unknown");
            if (string.IsNullOrWhiteSpace(unknownText))
                unknownText = "Unknown";

            nint windowHandle = App.MainWindow?.GetWindowHandle() ?? 0;

            // Capture everything on background thread with per-probe fault isolation
            var results = await Task.Run(() =>
            {
                // Software
                var activationType = SafeProbe(WindowsInformation.GetWindowsActivationType, WindowsActivationType.Unknown);
                var locale = SafeProbe(WindowsInformation.GetLocale, unknownText);
                var localIP = SafeProbe(WindowsInformation.GetLocalIP, unknownText);

                // Hardware
                var cpuArch = SafeProbe(CPU.GetArchitecture, unknownText);
                var pagefileSize = SafeProbe(RAM.GetPageFileSize, 0L);
                var res = SafeProbe(() => Display.GetDisplayResolution(), default);
                var refreshRate = SafeProbe(Display.GetDisplayRefreshRate, 0u);
                var winSpace = SafeProbe(Storage.GetWindowsDriveOccupiedSpacePercentage, 0.0);
                var totalSpace = SafeProbe(Storage.GetTotalOccupiedSpacePercentage, 0.0);
                var manufacturer = SafeProbe(Device.GetDeviceManufacturer, unknownText);
                var model = SafeProbe(Device.GetDeviceModel, unknownText);
                var motherboard = SafeProbe(Device.GetMotherboardModel, unknownText);

                // User
                var isMsAccount = SafeProbe(UserInformation.IsMicrosoftAccount, false);
                var licenseOwners = SafeProbe(WindowsInformation.GetLicenseOwners, unknownText);
                var passwordExpiry = SafeProbe(UserInformation.GetPasswordExpiry, unknownText);

                // Activation severity
                var severity = activationType switch
                {
                    WindowsActivationType.Unlicensed => InfoBarSeverity.Error,
                    WindowsActivationType.Activated => InfoBarSeverity.Success,
                    WindowsActivationType.GracePeriod => InfoBarSeverity.Warning,
                    WindowsActivationType.NonGenuine => InfoBarSeverity.Error,
                    WindowsActivationType.ExtendedGracePeriod => InfoBarSeverity.Warning,
                    _ => InfoBarSeverity.Informational
                };

                // Scale
                var scale = SafeProbe(() =>
                {
                    unsafe
                    {
                        var factor = Display.GetScale(new((void*)windowHandle));
                        return factor > 0
                            ? (factor * 100).ToString((IFormatProvider?)null) + "%"
                            : unknownText;
                    }
                }, unknownText);

                return new
                {
                    activationType,
                    locale,
                    localIP,
                    cpuArch,
                    pagefileSize,
                    res,
                    refreshRate,
                    winSpace,
                    totalSpace,
                    manufacturer,
                    model,
                    motherboard,
                    isMsAccount,
                    licenseOwners,
                    passwordExpiry,
                    severity,
                    scale
                };
            }).ConfigureAwait(true);

            if (_disposed)
                return;

            // Resolve localized string on the UI thread after probing completes
            var activationInfo = LocalizedResource.GetLocalizedString(results.activationType switch
            {
                WindowsActivationType.Unlicensed => "ActivationStatusUnlicensed",
                WindowsActivationType.Activated => "ActivationStatusActivated",
                WindowsActivationType.GracePeriod => "ActivationStatusGracePeriod",
                WindowsActivationType.NonGenuine => "ActivationStatusNonGenuine",
                WindowsActivationType.ExtendedGracePeriod => "ActivationStatusExtendedGracePeriod",
                _ => "ActivationStatusUnknown"
            });

            // Marshal all results back to UI thread in one shot
            ViewModel.WindowsActivationInfo = activationInfo;
            ViewModel.Locale = results.locale;
            ViewModel.LocalIP = MainViewModel.LocalizeSystemValue(results.localIP);
            ViewModel.CpuArchitecture = MainViewModel.LocalizeSystemValue(results.cpuArch);
            ViewModel.PagefileSize = results.pagefileSize;
            ViewModel.DisplayResolution = results.res.cx > 0 && results.res.cy > 0
                ? LocalizedResource.GetLocalizedStringFromTemplate("DisplayResolutionFormat", results.res.cx, results.res.cy)
                : unknownText;
            ViewModel.DisplayRefreshRate = results.refreshRate > 0
                ? LocalizedResource.GetLocalizedStringFromTemplate("DisplayRefreshRateFormat", results.refreshRate)
                : unknownText;
            ViewModel.WindowsOccupiedSpace = results.winSpace;
            ViewModel.WindowsOccupiedSpaceString = ((int)results.winSpace).ToString((IFormatProvider?)null);
            ViewModel.TotalOccupiedSpace = results.totalSpace;
            ViewModel.TotalOccupiedSpaceString = ((int)results.totalSpace).ToString((IFormatProvider?)null);
            ViewModel.DeviceManufacturer = MainViewModel.LocalizeSystemValue(results.manufacturer);
            ViewModel.DeviceModel = MainViewModel.LocalizeSystemValue(results.model);
            ViewModel.MotherboardModel = MainViewModel.LocalizeSystemValue(results.motherboard);
            ViewModel.IsMicrosoftAccount = results.isMsAccount;
            ViewModel.LicenseOwners = MainViewModel.LocalizeSystemValue(results.licenseOwners);
            ViewModel.PasswordExpiryDate = MainViewModel.LocalizeSystemValue(results.passwordExpiry);
            WindowsActivationSeverity = results.severity;
            ViewModel.Scale = results.scale;
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "About Deferred Load",
                "Failed to load deferred system information.",
                LogMessageSeverity.Error,
                ex);
        }
    }

    private void LiveHardwareFeed_OnUpdate(object? sender, HardwareFeedUpdateEventArgs e)
    {
        if (_disposed)
            return;

        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed)
                return;

            ViewModel.CpuUsage = e.CpuUsage;
            ViewModel.RamUsage = e.RamUsagePercent;
            ViewModel.GpuUsage = e.GpuUsage;
            ViewModel.Uptime = LocalizedResource.GetLocalizedStringFromTemplate("UptimeFormat", (int)e.Uptime.TotalDays, e.Uptime.Hours, e.Uptime.Minutes);
        });
    }

    private void UpdateSize(Windows.Foundation.Size size)
    {
        ViewModel.ShowExpandedView = !(size.Width < 680 || size.Height < 680);
        UpdateHardwareFeedState();
    }

    [RelayCommand] private void CopyWindowsVersion() 
        => CopyToClipboard(ViewModel.DetailedWindowsVersion);

    [RelayCommand] private void CopyFirstFour()
        => CopyToClipboard($"{ViewModel.DetailedWindowsVersion}\n{ViewModel.OSName}\n{ViewModel.InstalledOnDate}\n{ViewModel.ComputerName}");

    [RelayCommand] private void CopyLicenseOwners()
        => CopyToClipboard(ViewModel.LicenseOwners);

    [RelayCommand] private static void CopyReboundVersion()
        => CopyToClipboard(Variables.ReboundVersion);

    [RelayCommand] public static async Task OpenUserFolderAsync()
        => await Launcher.LaunchFolderPathAsync(UserInformation.GetUserFolder());

    [RelayCommand]
    private static void LegacyLaunch()
    { 
        if (Application.Current is App app)
            app.LaunchLegacy(string.Empty);
    }

    [RelayCommand]
    private static async Task OpenWinActivation()
    {
        var uri = new Uri("ms-settings:activation");
        if (!await Launcher.LaunchUriAsync(uri) && App.MainWindow != null)
        {
            await App.MainWindow.ShowMessageDialogAsync(
                LocalizedResource.GetLocalizedString("ActivationSettingsErrorMessage"),
                LocalizedResource.GetLocalizedString("ActivationSettingsErrorTitle")
                ).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private static async Task ViewMoreAsync()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "msinfo32.exe",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            if (App.MainWindow != null)
            {
                await App.MainWindow.ShowMessageDialogAsync(
                    LocalizedResource.GetLocalizedStringFromTemplate("SystemInformationErrorMessage", ex.Message),
                    LocalizedResource.GetLocalizedString("SystemInformationErrorTitle")
                    ).ConfigureAwait(false);
            }
        }
    }

    // Boilerplate code
    private static void CopyToClipboard(string content)
    {
        var package = new DataPackage();
        package.SetText(content);
        Clipboard.SetContent(package);
    }

    [RelayCommand]
    private void CloseWindow()
    {
        CleanupResources();
        App.MainWindow?.Close();
    }
}
