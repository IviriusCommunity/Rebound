// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Rebound.Core.Settings;

namespace Rebound.Hub.ViewModels;

internal partial class SettingsViewModel : ObservableObject
{
    [ObservableProperty] public partial bool ShowBlurAndGlow { get; set; }

    [ObservableProperty] public partial bool ManageStoreApps { get; set; }

    [ObservableProperty] public partial bool EnableLegacyLaunch { get; set; } = true;

    [ObservableProperty] public partial bool Verbose { get; set; }

    public SettingsViewModel()
    {
        DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            ShowBlurAndGlow = SettingsManager.GetValue("ShowBlurAndGlow", "rebound", true);
            ManageStoreApps = SettingsManager.GetValue("ManageStoreApps", "rebound", false);
            EnableLegacyLaunch = SettingsManager.GetValue("EnableLegacyLaunch", "rebound", true);
            Verbose = SettingsManager.GetValue("Verbose", "rebound", false);
        });
    }

    partial void OnShowBlurAndGlowChanged(bool value)
    {
        UpdateSettings();
    }

    partial void OnManageStoreAppsChanged(bool value)
    {
        UpdateSettings();
    }

    partial void OnVerboseChanged(bool value)
    {
        UpdateSettings();
    }

    partial void OnEnableLegacyLaunchChanged(bool value)
    {
        UpdateSettings();
    }

    private void UpdateSettings()
    {
        DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            SettingsManager.SetValue("ShowBlurAndGlow", "rebound", ShowBlurAndGlow);
            SettingsManager.SetValue("ManageStoreApps", "rebound", ManageStoreApps);
            SettingsManager.SetValue("EnableLegacyLaunch", "rebound", EnableLegacyLaunch);
            SettingsManager.SetValue("Verbose", "rebound", Verbose);
        });
    }
}