// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;

using DesktopFlyouts;

using Microsoft.UI.Xaml;

using System;
using System.Threading.Tasks;
using Windows.System;

namespace Rebound.ServiceHost.Views;

internal sealed partial class SystemTrayFlyout : DesktopFlyout
{
    public SystemTrayFlyout()
    {
        InitializeComponent();
        // DesktopFlyout is a DependencyObject, so its XAML cannot use x:Bind.
        RunButton.Command = LaunchReboundHubCommand;
        ExitButton.Command = ExitReboundCommand;
    }

    [RelayCommand]
    public static async Task LaunchReboundHubAsync()
        => await Launcher.LaunchUriAsync(new("rebound-hub:"));

    [RelayCommand]
    public static void ExitRebound()
        => App.Shutdown();
}
