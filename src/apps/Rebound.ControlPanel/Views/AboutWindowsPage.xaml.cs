// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rebound.ControlPanel.ViewModels;
using Rebound.Core.Settings;
using Rebound.Core.SystemInformation.Hardware;
using Rebound.Core.SystemInformation.Software;
using System;
using System.Threading.Tasks;

namespace Rebound.ControlPanel.Views;

internal sealed partial class AboutWindowsPage : Page
{
    [GeneratedDependencyProperty(DefaultValue = InfoBarSeverity.Informational)] public partial InfoBarSeverity WindowsActivationSeverity { get; set; }

    [GeneratedDependencyProperty(DefaultValue = "ms-appx:///")] public partial string? CustomLogoPath { get; set; }

    AboutWindowsViewModel ViewModel { get; } = new();

    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

    public AboutWindowsPage()
    {
        InitializeComponent();
        Loaded += MainPage_Loaded;
        Unloaded += MainPage_Unloaded;
    }

    private void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainPage_Loaded;

        // Fast registry-only init
        ViewModel.InitializePrimarySoftware();

        // Heavy hardware/WMI/storage/activation queries run off the UI thread
        _ = LoadDeferredAsync();

        ViewModel._listener.SettingChanged += OnSettingChanged;

        UpdateCustomBranding();
    }

    private void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        Unloaded -= MainPage_Unloaded;
        ViewModel._listener.SettingChanged -= OnSettingChanged;
        ViewModel.Dispose();
    }

    private void OnSettingChanged(object? sender, SettingChangedEventArgs e)
    {
        _ = _dispatcherQueue.EnqueueAsync(UpdateCustomBranding);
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
            CustomLogoPath = "ms-appx:///Assets/ControlPanel.ico";
            ViewModel.ShowCustomBranding = false;
        }
    }

    private async Task LoadDeferredAsync()
    {
        try
        {
            var results = await Task.Run(() =>
            {
                long installedRam = 0, usableRam = 0, pagefileSize = 0;
                double windowsOccupied = 0, totalOccupied = 0;
                string cpuName = "Unknown", cpuArch = "Unknown", gpuName = "Unknown";
                string manufacturer = "Unknown", model = "Unknown", motherboard = "Unknown";

                try { installedRam = RAM.GetInstalledRam(); } catch { }
                try { usableRam = RAM.GetUsableRam(); } catch { }
                try { cpuName = CPU.GetName(); } catch { }
                try { cpuArch = CPU.GetArchitecture(); } catch { }
                try { gpuName = GPU.GetName(); } catch { }
                try { pagefileSize = RAM.GetPageFileSize(); } catch { }
                try { windowsOccupied = Storage.GetWindowsDriveOccupiedSpacePercentage(); } catch { }
                try { totalOccupied = Storage.GetTotalOccupiedSpacePercentage(); } catch { }
                try { manufacturer = Device.GetDeviceManufacturer(); } catch { }
                try { model = Device.GetDeviceModel(); } catch { }
                try { motherboard = Device.GetMotherboardModel(); } catch { }

                var activationType = WindowsActivationType.Unknown;
                try { activationType = WindowsInformation.GetWindowsActivationType(); } catch { }

                var activationInfo = activationType switch
                {
                    WindowsActivationType.Unlicensed => "Unlicensed",
                    WindowsActivationType.Activated => "Activated",
                    WindowsActivationType.GracePeriod => "Grace period",
                    WindowsActivationType.NonGenuine => "Non-genuine",
                    WindowsActivationType.ExtendedGracePeriod => "Extended grace period",
                    _ => "Unknown"
                };

                var severity = activationType switch
                {
                    WindowsActivationType.Unlicensed => InfoBarSeverity.Error,
                    WindowsActivationType.Activated => InfoBarSeverity.Success,
                    WindowsActivationType.GracePeriod => InfoBarSeverity.Warning,
                    WindowsActivationType.NonGenuine => InfoBarSeverity.Error,
                    WindowsActivationType.ExtendedGracePeriod => InfoBarSeverity.Warning,
                    _ => InfoBarSeverity.Informational
                };

                return new
                {
                    installedRam,
                    usableRam,
                    cpuName,
                    cpuArch,
                    gpuName,
                    pagefileSize,
                    windowsOccupied,
                    totalOccupied,
                    manufacturer,
                    model,
                    motherboard,
                    activationInfo,
                    severity
                };
            }).ConfigureAwait(true);

            ViewModel.InstalledRam = results.installedRam;
            ViewModel.UsableRam = results.usableRam;
            ViewModel.CpuName = results.cpuName;
            ViewModel.CpuArchitecture = results.cpuArch;
            ViewModel.GpuName = results.gpuName;
            ViewModel.PagefileSize = results.pagefileSize;
            ViewModel.WindowsOccupiedSpace = results.windowsOccupied;
            ViewModel.WindowsOccupiedSpaceString = ((int)results.windowsOccupied).ToString((IFormatProvider?)null);
            ViewModel.TotalOccupiedSpace = results.totalOccupied;
            ViewModel.TotalOccupiedSpaceString = ((int)results.totalOccupied).ToString((IFormatProvider?)null);
            ViewModel.DeviceManufacturer = results.manufacturer;
            ViewModel.DeviceModel = results.model;
            ViewModel.MotherboardModel = results.motherboard;
            ViewModel.WindowsActivationInfo = results.activationInfo;
            WindowsActivationSeverity = results.severity;
        }
        catch { }
    }
}