// Copyright (C) Ivirius(TM) Community 2020 - 2025. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

using Rebound.Core;
using Rebound.Core.IPC;
using Rebound.Core.SystemInformation.Software;
using Rebound.Core.UI;
using Rebound.Core.UI.Application;
using Rebound.Core.UI.Windowing;
using Rebound.Forge.Engines;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Windows.UI;

using WinUIEx;

namespace Rebound.Cleanup;

#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable CA1515 // Consider making public types internal

public partial class App : Application
{
    public PipeClient? ReboundPipeClient { get; private set; }

    public static SingleInstanceAppService SingleInstanceAppService { get; } = new("Rebound.Cleanup", executionAlias: "rebound-cleanup.exe");

    public static string? InitialDriveRoot { get; set; }

    public string LegacyExecutableName { get; } = "cleanmgr.exe";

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

            var trimmedArgs = StripExecutablePrefixes(e.LaunchArguments);

            if (TryParseDriveSwitch(trimmedArgs, out var driveRoot))
            {
                InitialDriveRoot = driveRoot;
                trimmedArgs = string.Empty;
            }

            // Legacy launch
            if (!string.IsNullOrWhiteSpace(trimmedArgs))
            {
                // This app cannot accept arguments since those are passed on to the command line
                // interface in the original, so that behavior must be preserved for Windows'
                // background cleaning tasks; otherwise, the app will appear for a few seconds
                // on the screen, completely unclickable, and will vanish without a trace.
                LaunchLegacy(trimmedArgs);

                // The application itself shouldn't handle more logic from here
                return;
            }

        DirectStartup:

            UIDispatcher ??= DispatcherQueue.GetForCurrentThread();

            ReboundLogger.WriteToLog(
                "Application Launch",
                "Displaying the UI...",
                LogMessageSeverity.Message);

            // Spawn or activate the main window regardless of whether a prior launch took the legacy exit path
            if (MainWindow != null)
            {
                if (InitialDriveRoot is not null &&
                    MainWindow.Content is Microsoft.UI.Xaml.Controls.Frame frame &&
                    frame.Content is Views.MainPage mainPage)
                {
                    mainPage.SelectDrive(InitialDriveRoot);
                    InitialDriveRoot = null;
                }
                MainWindow.BringToFront();
            }
            else
            {
                CreateMainWindow();
            }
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

    private static string StripExecutablePrefixes(string rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
            return string.Empty;

        var trimmed = rawArgs.Trim();
        var systemCleanmgr = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cleanmgr.exe");
        var aliasPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            "rebound-cleanup.exe");

        string[] prefixes =
        [
            systemCleanmgr,
            aliasPath,
            Environment.ProcessPath ?? string.Empty,
            "rebound-cleanup.exe",
            "rebound-cleanup",
            "cleanmgr.exe",
            "cleanmgr"
        ];

        foreach (var prefix in prefixes)
        {
            if (string.IsNullOrEmpty(prefix))
                continue;

            var quoted = $"\"{prefix}\"";
            if (trimmed.StartsWith(quoted, StringComparison.OrdinalIgnoreCase) &&
                (trimmed.Length == quoted.Length || char.IsWhiteSpace(trimmed[quoted.Length])))
            {
                trimmed = trimmed[quoted.Length..].Trim();
                break;
            }

            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                (trimmed.Length == prefix.Length || char.IsWhiteSpace(trimmed[prefix.Length])))
            {
                trimmed = trimmed[prefix.Length..].Trim();
                break;
            }
        }

        return trimmed;
    }

    private static bool TryParseDriveSwitch(string args, out string driveRoot)
    {
        driveRoot = string.Empty;
        if (string.IsNullOrWhiteSpace(args))
            return false;

        var span = args.AsSpan().Trim();
        if (span.Length < 3 || (span[0] != '/' && span[0] != '-') || (span[1] != 'd' && span[1] != 'D'))
            return false;

        var rest = span[2..];
        if (rest.Length == 0)
            return false;

        if (rest[0] == ':')
            rest = rest[1..];
        else if (char.IsWhiteSpace(rest[0]))
            rest = rest.TrimStart();
        else
            return false;

        if (rest.Length == 0 || !char.IsAsciiLetter(rest[0]))
            return false;

        var letter = char.ToUpperInvariant(rest[0]);
        var afterLetter = rest[1..];
        if (afterLetter.Length == 0 ||
            (afterLetter.Length == 1 && afterLetter[0] == ':') ||
            (afterLetter.Length == 2 && afterLetter[0] == ':' && (afterLetter[1] == '\\' || afterLetter[1] == '/')))
        {
            driveRoot = $"{letter}:\\";
            return true;
        }

        return false;
    }

    public void LaunchLegacy(string args)
        => _ = _legacyLauncher.LaunchAsync(LegacyExecutableName, args);

    public static void CreateMainWindow()
    {
        try
        {
            MainWindow = new MainWindow
            {
                MinWidth = 400,
                MinHeight = 600,
                PersistenceId = "Rebound.Cleanup.MainWindow",
                Title = "Disk Cleanup"
            };

            // Default window size
            if (WindowManager.PersistenceStorage?.TryGetValue("Rebound.Cleanup.MainWindow", out _) != true)
            {
                MainWindow.Width = 400;
                MainWindow.Height = 640;
            }

            // Spawn the window
            MainWindow.Activate();

            // Window properties
            MainWindow.AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            MainWindow.AppWindow.TitleBar.ButtonBackgroundColor =
            MainWindow.AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            MainWindow.AppWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(80, 120, 120, 120);
            MainWindow.AppWindow.TitleBar.ButtonPressedBackgroundColor = Color.FromArgb(40, 120, 120, 120);
            MainWindow.AppWindow.SetTaskbarIcon($"{AppContext.BaseDirectory}\\Assets\\cleanmgr.ico");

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
