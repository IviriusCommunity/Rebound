// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;

using Rebound.Core.Settings;

namespace Rebound.ControlPanel.ViewModels;

internal partial class RootViewModel : ObservableObject
{
    public SettingsListener _listener;

    [ObservableProperty] public partial bool CanGoBack { get; set; }

    [ObservableProperty] public partial bool CanGoForward { get; set; }

    [ObservableProperty] public partial bool CollapseLeftItems { get; set; }

    [ObservableProperty] public partial bool CollapseRightItems { get; set; }

    [ObservableProperty] public partial string Username { get; set; }

    [ObservableProperty] public partial string PageAddress { get; set; }

    [ObservableProperty] public partial bool IsMicrosoftAccount { get; set; }

    [ObservableProperty] public partial bool EnableLegacyLaunch { get; set; } = true;

    public RootViewModel()
    {
        _listener = new SettingsListener();
    }

    public void UpdateSettings()
    {
        EnableLegacyLaunch = SettingsManager.GetValue("EnableLegacyLaunch", "rebound", true);
    }
}