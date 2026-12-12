// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Rebound.Core.Environment;
using Rebound.Core.Native.Windows;
using Rebound.Core.SystemInformation.Software;
using Rebound.Forge;
using Rebound.Forge.Engines;
using System;
using System.Threading.Tasks;

namespace Rebound.ControlPanel.ViewModels;

internal partial class SystemConfigurationViewModel : ObservableObject
{
    private readonly bool _initializing = true;

    // Properties
    [ObservableProperty] public partial bool IsElevated { get; set; }
    [ObservableProperty] public partial bool IsRestartRequired { get; set; } = false;

    // Settings
    [ObservableProperty] public partial string ComputerName { get; set; }
    [ObservableProperty] public partial string ComputerDescription { get; set; }
    [ObservableProperty] public partial bool InstallOemApps { get; set; }

    public SystemConfigurationViewModel()
    {
        // Properties
        IsElevated = ApplicationEnvironment.IsRunningAsAdmin();

        // Settings
        ComputerName = WindowsInformation.GetComputerName();
        ComputerDescription = WindowsInformation.GetComputerDescription();

        if (IsElevated)
        {
            InstallOemApps = !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine,
                RegistrySettingsCatalog.InstallOemApps.KeyPath!,
                RegistrySettingsCatalog.InstallOemApps.ValueName!);
        }

        _initializing = false;
    }

    partial void OnInstallOemAppsChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(RegistryHive.LocalMachine,
            RegistrySettingsCatalog.InstallOemApps.KeyPath!,
            RegistrySettingsCatalog.InstallOemApps.ValueName!, !value);
    }

    partial void OnComputerNameChanged(string value)
    {
        if (_initializing)
            return;

        if (ComputerName != WindowsInformation.GetComputerName()) // Check if there's changes
            if (WindowsInformation.IsValidComputerName(ComputerName)) // Validate
            {
                if (WindowsInformation.SetComputerName(ComputerName))
                    IsRestartRequired = true;
            }
    }

    partial void OnComputerDescriptionChanged(string value)
    {
        if (_initializing)
            return;

        if (ComputerDescription != WindowsInformation.GetComputerDescription()) // Check if there's changes
            if (WindowsInformation.IsValidComputerDescription(ComputerDescription)) // Validate
                WindowsInformation.SetComputerDescription(ComputerDescription);
    }

    [RelayCommand]
    public static async Task RestartAsync()
    {
        if (App.MainWindow?.Content?.XamlRoot is { } xamlRoot)
        {
            var dialog = new ContentDialog
            {
                Title = "Restart your PC?",
                Content = "Save any open work before restarting. Unsaved changes in other apps may be lost.",
                PrimaryButtonText = "Restart now",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = xamlRoot
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
        }

        Shutdown.RestartNow(false);
    }
}
