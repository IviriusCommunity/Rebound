// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.WinUI.Helpers;

using DesktopFlyouts;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

using Rebound.Core;
using Rebound.Core.UI;
using Rebound.Forge.Engines;
using Rebound.ServiceHost.Modules;
using Rebound.ServiceHost.Modules.Menus;
using Rebound.ServiceHost.Views;

using System;
using System.Globalization;
using System.IO;

using Windows.UI.ViewManagement;

using WinUIEx;

namespace Rebound.ServiceHost;

public partial class App : Application
{
    private SingleInstanceAppService SingleInstanceAppService { get; } = new("Rebound.ServiceHost");

    private static DLLInjectionModule DLLInjectionModule { get; } = new();

    private static LauncherModule LauncherModule { get; } = new();

    private static MenusModule MenusModule { get; } = new(DispatcherQueue.GetForCurrentThread());

    public App()
    {
        InitializeComponent();
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        UnhandledException += (s, e) =>
        {
            ReboundLogger.WriteToLog(
                "Unhandled Exception",
                "An unhandled exception was caught in the application.",
                LogMessageSeverity.Error,
                e.Exception);
            // The environment is too unstable for execution to continue
            Current.Exit();
        };

        SingleInstanceAppService.Launched += OnSingleInstanceLaunched;
        SingleInstanceAppService.Launch();
    }

    public static SystemTrayIcon? TrayIcon { get; set; }

    internal static SystemTrayFlyout? TrayMenuFlyout { get; set; }

    private readonly UISettings _uiSettings = new();

    private DispatcherQueue _dispatcherQueue;
    private static readonly RegistryKey PersonalizeKey =
        Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")!;

    private static bool IsShellDark
    {
        get
        {
            object? value = PersonalizeKey?.GetValue("SystemUsesLightTheme");

            return value is null || Convert.ToInt32(value, CultureInfo.CurrentCulture) == 0;
        }
    }

    private async void OnSingleInstanceLaunched(object? sender, SingleInstanceLaunchEventArgs e)
    {
        if (e.IsFirstLaunch)
        {
            _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

            TrayMenuFlyout = new();

            TrayIcon = new SystemTrayIcon(
                iconPath: Path.Combine(AppContext.BaseDirectory, "Assets", $"Rebound{(IsShellDark ? "Dark" : string.Empty)}.ico"),
                tooltip: "Rebound - Running",
                id: new Guid("e6e816a0-71ef-425f-bbe1-a20fc7abbef5"));

            TrayIcon.LeftClicked += TrayIcon_LeftClicked;
            TrayIcon.Show();

            _uiSettings.ColorValuesChanged += OnColorValuesChanged;

            DLLInjectionModule.Start();
            LauncherModule.Start();

            // Unstable
            //MenusModule.Start();
        }
    }

    private void OnColorValuesChanged(UISettings sender, object args)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            TrayIcon?.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", $"Rebound{(IsShellDark ? "Dark" : string.Empty)}.ico"));
        });
    }

    private void TrayIcon_LeftClicked(object? sender, MouseEventReceivedEventArgs e)
    {
        if (sender is SystemTrayIcon trayIcon && trayIcon.TryGetBounds(out var bounds))
            TrayMenuFlyout?.Show(DesktopFlyoutPosition.ForTaskbarAnchor(new()
            {
                X = bounds.X + bounds.Width / 2,
                Y = bounds.Y
            }));
    }
}