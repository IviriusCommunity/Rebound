// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;

using DesktopFlyouts;

using Microsoft.UI.Xaml;

using Rebound.Core;
using Rebound.Forge.Engines;

namespace Rebound.ServiceHost.Views;

internal sealed partial class SystemTrayFlyout : DesktopFlyout
{
    public SystemTrayFlyout()
    {
        InitializeComponent();
    }

    [RelayCommand]
    public static void LaunchReboundHub()
        => ApplicationLaunchEngine.LaunchApp(Variables.ReboundHubPackageFamilyName);

    [RelayCommand]
    public static void ExitRebound()
        => App.Shutdown();
}
