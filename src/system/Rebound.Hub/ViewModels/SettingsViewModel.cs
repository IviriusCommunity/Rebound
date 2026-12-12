// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using Rebound.Core.Settings;

namespace Rebound.Hub.ViewModels;

internal partial class SettingsViewModel : ObservableObject
{
    private bool _isInitializing;

    [ObservableProperty] public partial bool ShowBlurAndGlow { get; set; }

    [ObservableProperty] public partial bool ManageStoreApps { get; set; }

    [ObservableProperty] public partial bool EnableLegacyLaunch { get; set; } = true;

    [ObservableProperty] public partial bool Verbose { get; set; }

    public SettingsViewModel()
    {
        _isInitializing = true;
        try
        {
            ShowBlurAndGlow = SettingsManager.GetValue("ShowBlurAndGlow", "rebound", true);
            ManageStoreApps = SettingsManager.GetValue("ManageStoreApps", "rebound", false);
            EnableLegacyLaunch = SettingsManager.GetValue("EnableLegacyLaunch", "rebound", true);
            Verbose = SettingsManager.GetValue("Verbose", "rebound", false);
        }
        finally
        {
            _isInitializing = false;
        }
    }

    partial void OnShowBlurAndGlowChanged(bool value)
    {
        if (!_isInitializing)
            SettingsManager.SetValue("ShowBlurAndGlow", "rebound", value);
    }

    partial void OnManageStoreAppsChanged(bool value)
    {
        if (!_isInitializing)
            SettingsManager.SetValue("ManageStoreApps", "rebound", value);
    }

    partial void OnEnableLegacyLaunchChanged(bool value)
    {
        if (!_isInitializing)
            SettingsManager.SetValue("EnableLegacyLaunch", "rebound", value);
    }

    partial void OnVerboseChanged(bool value)
    {
        if (!_isInitializing)
            SettingsManager.SetValue("Verbose", "rebound", value);
    }
}
