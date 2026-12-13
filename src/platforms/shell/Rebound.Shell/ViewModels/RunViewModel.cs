// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using Rebound.Core.Settings;
using System.Collections.ObjectModel;

namespace Rebound.Shell.Run;

internal partial class RunViewModel : ObservableObject
{
    public SettingsListener _listener;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunButtonEnabled))]
    public partial string Path { get; set; } = string.Empty;

    [ObservableProperty] public partial bool EnableLegacyLaunch { get; set; } = true;

    [ObservableProperty]
    public partial bool RunAsAdmin { get; set; }

    public bool IsRunButtonEnabled => !string.IsNullOrEmpty(Path) && !string.IsNullOrWhiteSpace(Path);

    public RunViewModel()
    {
        _listener = new SettingsListener();
    }

    public void UpdateSettings()
    {
        EnableLegacyLaunch = SettingsManager.GetValue("EnableLegacyLaunch", "rebound", true);
    }

    public ObservableCollection<string> RunHistory { get; } = [];
}