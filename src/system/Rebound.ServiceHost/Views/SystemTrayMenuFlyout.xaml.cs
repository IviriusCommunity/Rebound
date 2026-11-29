// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;

using DesktopFlyouts;

using Microsoft.UI.Xaml;

using Rebound.Forge.Engines;

namespace Rebound.ServiceHost.Views;

internal sealed partial class SystemTrayMenuFlyout : DesktopMenuFlyout
{
    public SystemTrayMenuFlyout()
    {
        InitializeComponent();
    }

    [RelayCommand]
    public static void LaunchReboundHub()
        => ApplicationLaunchEngine.LaunchApp("Rebound.Hub_rcz2tbwv5qzb8");

    [RelayCommand]
    public static void ExitRebound()
        => Application.Current.Exit();
}
