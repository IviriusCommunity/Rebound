// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using DesktopFlyouts;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

using Rebound.Core;
using Rebound.Core.UI;
using Rebound.Forge.Engines;
using Rebound.ServiceHost.Modules;
using Rebound.ServiceHost.Views;

using System;
using System.Globalization;
using System.IO;
using System.Threading;

using Windows.UI.ViewManagement;

using WinUIEx;

namespace Rebound.ServiceHost;

public partial class App : Application
{
    private static SingleInstanceAppService? SingleInstanceAppService { get; set; }

    private static ProgramAssociationCache? ProgramAssociationCache { get; set; }

    private static DLLInjectionModule? DLLInjectionModule { get; set; }

    private static LauncherModule? LauncherModule { get; set; }

    private static App? _instance;
    private static int _shuttingDown;

    public App()
    {
        _instance = this;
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
            Shutdown();
        };

        SingleInstanceAppService = new("Rebound.ServiceHost");
        SingleInstanceAppService.Launched += OnSingleInstanceLaunched;
        SingleInstanceAppService.Launch();
    }

    public static SystemTrayIcon? TrayIcon { get; set; }

    internal static SystemTrayFlyout? TrayMenuFlyout { get; set; }

    private readonly UISettings _uiSettings = new();

    private DispatcherQueue? _dispatcherQueue;
    private static RegistryKey? PersonalizeKey =
        Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");

    private static bool IsShellDark
    {
        get
        {
            object? value = PersonalizeKey?.GetValue("SystemUsesLightTheme");

            return value is null || Convert.ToInt32(value, CultureInfo.CurrentCulture) == 0;
        }
    }

    internal static void Shutdown()
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) != 0)
            return;

        var instance = _instance;
        if (instance is not null)
        {
            try { instance._uiSettings.ColorValuesChanged -= instance.OnColorValuesChanged; } catch { }
        }

        try { DLLInjectionModule?.Dispose(); } catch { }
        DLLInjectionModule = null;

        try { LauncherModule?.Dispose(); } catch { }
        LauncherModule = null;

        try { ProgramAssociationCache?.Dispose(); } catch { }
        ProgramAssociationCache = null;

        try { TrayIcon?.Dispose(); } catch { }
        TrayIcon = null;

        try { PersonalizeKey?.Dispose(); } catch { }
        PersonalizeKey = null;

        try { SingleInstanceAppService?.Dispose(); } catch { }
        SingleInstanceAppService = null;

        var dispatcher = instance?._dispatcherQueue;
        if (dispatcher is not null && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(() =>
            {
                try { TrayMenuFlyout?.Dispose(); } catch { }
                TrayMenuFlyout = null;
                Current.Exit();
            });
        }
        else
        {
            try { TrayMenuFlyout?.Dispose(); } catch { }
            TrayMenuFlyout = null;
            Current.Exit();
        }
    }

    private void OnSingleInstanceLaunched(object? sender, SingleInstanceLaunchEventArgs e)
    {
        if (e.IsFirstLaunch)
        {
            _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

            try
            {
                TrayMenuFlyout = new();
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "ServiceHost",
                    "Failed to initialize the tray flyout.",
                    LogMessageSeverity.Error,
                    ex);
            }

            TrayIcon = new SystemTrayIcon(
                iconPath: Path.Combine(AppContext.BaseDirectory, "Assets", $"Rebound{(IsShellDark ? "Dark" : string.Empty)}.ico"),
                tooltip: "Rebound - Running",
                id: new Guid("e6e816a0-71ef-425f-bbe1-a20fc7abbef5"));

            TrayIcon.LeftClicked += TrayIcon_LeftClicked;
            TrayIcon.Show();

            _uiSettings.ColorValuesChanged += OnColorValuesChanged;

            try
            {
                ProgramAssociationCache = new();
                ProgramAssociationCache.Start();
            }
            catch (Exception ex)
            {
                try { ProgramAssociationCache?.Dispose(); } catch { }
                ProgramAssociationCache = null;
                ReboundLogger.WriteToLog(
                    "ServiceHost",
                    "Failed to start program association cache.",
                    LogMessageSeverity.Error,
                    ex);
            }

            try
            {
                DLLInjectionModule = new();
                DLLInjectionModule.Start();
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "ServiceHost",
                    "Failed to start DLL injection module.",
                    LogMessageSeverity.Error,
                    ex);
            }

            try
            {
                LauncherModule = new();
                LauncherModule.Start();
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "ServiceHost",
                    "Failed to start launcher module.",
                    LogMessageSeverity.Error,
                    ex);
            }
        }
    }

    private void OnColorValuesChanged(UISettings sender, object args)
    {
        if (Volatile.Read(ref _shuttingDown) != 0)
            return;

        _dispatcherQueue?.TryEnqueue(() =>
        {
            if (Volatile.Read(ref _shuttingDown) != 0)
                return;

            TrayIcon?.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", $"Rebound{(IsShellDark ? "Dark" : string.Empty)}.ico"));
        });
    }

    private void TrayIcon_LeftClicked(object? sender, MouseEventReceivedEventArgs e)
    {
        if (Volatile.Read(ref _shuttingDown) != 0)
            return;

        if (sender is SystemTrayIcon trayIcon && trayIcon.TryGetBounds(out var bounds))
        {
            try
            {
                TrayMenuFlyout?.Show(DesktopFlyoutPosition.ForTaskbarAnchor(new()
                {
                    X = bounds.X + bounds.Width / 2,
                    Y = bounds.Y
                }));
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "ServiceHost",
                    "Failed to open the tray flyout.",
                    LogMessageSeverity.Error,
                    ex);
            }
        }
    }
}
