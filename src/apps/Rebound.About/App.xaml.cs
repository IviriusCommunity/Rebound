// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Rebound.Core;
using Rebound.Core.IPC;
using Rebound.Core.UI;
using Rebound.Core.UI.Application;
using Rebound.Core.UI.Localizer;
using Rebound.Core.UI.Windowing;
using Rebound.Forge.Engines;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI;
using WinUIEx;

#pragma warning disable CA1031
#pragma warning disable CA1724

namespace Rebound.About;

#pragma warning disable CA1515 // Consider making public types internal
public partial class App : Application, IReboundLegacySupportApp, IReboundPipeClientApp
#pragma warning restore CA1515 // Consider making public types internal
{
    public PipeClient? ReboundPipeClient { get; private set; }

    private SingleInstanceAppService SingleInstanceAppService { get; } = new("Rebound.About");

    public string LegacyExecutableName { get; } = "winver.exe";

    public static DispatcherQueue? UIDispatcher { get; private set; }

    private readonly LegacyLaunchService _legacyLauncher;

    public App()
    {
        InitializeComponent();
        _legacyLauncher = new(() => MainWindow, CreateMainWindow);
        ReboundPipeClient = _legacyLauncher.PipeClient;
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

    private async void OnSingleInstanceLaunched(object? sender, SingleInstanceLaunchEventArgs e)
    {
        if (LegacyLaunchService.IsNotificationActivation(e)) return;
        try
        {
            ReboundLogger.WriteToLog(
                "Application Launch",
                "The application is starting.",
                LogMessageSeverity.Message);

            // Set locale
            Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = string.Empty;

            var isReboundInstalled = await ReboundPresenceEngine.IsReboundInstalledAsync().ConfigureAwait(true);

            // Check if Rebound is installed or not
            if (!isReboundInstalled)
            {
                ReboundLogger.WriteToLog(
                    "Rebound Installation Check",
                    "Rebound is not installed. The app will continue execution as undocked.",
                    LogMessageSeverity.Message);

                goto DirectStartup;
            }

            UIDispatcher ??= DispatcherQueue.GetForCurrentThread()
                ?? throw new InvalidOperationException(
                    "The WinUI UI DispatcherQueue is unavailable.");

            // If this is the application's initial launch, handle the required environment
            if (e.IsFirstLaunch)
            {
                ReboundLogger.WriteToLog(
                    "Rebound Environment Initialization",
                    "Initializing the Rebound environment for the current app...",
                    LogMessageSeverity.Message);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Initialize pipe client if not already initialized
                        ReboundPipeClient ??= new("REBOUND_LAUNCHER");

                        // Make sure Rebound Service Host exists
                        var started = ServiceHostEngine.StartServiceHost();
                        if (!started)
                        {
                            ReboundLogger.WriteToLog(
                                "Rebound Environment Initialization",
                                "Could not initialize Rebound Service Host.",
                                LogMessageSeverity.Error);
                            return;
                        }

                        // Connect to it
                        await ReboundPipeClient.ConnectAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        ReboundLogger.WriteToLog(
                            "Rebound Environment Initialization",
                            "Failed to initialize Rebound Service Host IPC connection.",
                            LogMessageSeverity.Error,
                            ex);
                    }
                });

                ReboundLogger.WriteToLog(
                    "Rebound Environment Initialization",
                    "Initializing the Rebound Service Host watchdog...",
                    LogMessageSeverity.Message);
            }

        DirectStartup:

            UIDispatcher ??= DispatcherQueue.GetForCurrentThread();

            ReboundLogger.WriteToLog(
                "Application Launch",
                "Displaying the UI...",
                LogMessageSeverity.Message);

            // Spawn or activate the main window regardless of whether a prior launch created it
            if (MainWindow != null)
                MainWindow.BringToFront();
            else
                CreateMainWindow();
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Application Launch",
                "Single instance launcher error - the application couldn't be launched.",
                LogMessageSeverity.Error,
                ex);

            // The environment is too unstable for execution to continue
            Current.Exit();
        }
    }

    public void LaunchLegacy(string args)
        => _ = _legacyLauncher.LaunchAsync(LegacyExecutableName, args);

    public static void CreateMainWindow()
    {
        try
        {
            MainWindow = new MainWindow
            {
                MinWidth = 440,
                MinHeight = 360,
                PersistenceId = "Rebound.About.MainWindow",
                Title = LocalizedResource.GetLocalizedString("WindowTitle")
            };

            // Default window size
            if (WindowManager.PersistenceStorage?.TryGetValue("Rebound.About.MainWindow", out _) != true)
            {
                MainWindow.Width = 500;
                MainWindow.Height = 764;
                MainWindow.Move(50, 50);
            }

            // Spawn the window
            MainWindow.Activate();

            // Window properties
            MainWindow.AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            MainWindow.AppWindow.TitleBar.ButtonBackgroundColor =
            MainWindow.AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            MainWindow.AppWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(80, 120, 120, 120);
            MainWindow.AppWindow.TitleBar.ButtonPressedBackgroundColor = Color.FromArgb(40, 120, 120, 120);
            MainWindow.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AboutWindows.ico"));

            ReboundWindowBackdrop.Register(MainWindow);
            ReboundWindowTheme.Register(MainWindow);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Application Launch",
                "Window creation error - the application couldn't create a main window.",
                LogMessageSeverity.Error,
                ex);

            // The environment is too unstable for execution to continue
            Current.Exit();
        }
    }

    public static WindowEx? MainWindow { get; set; }
}
