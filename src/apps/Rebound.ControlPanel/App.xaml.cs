// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

using Rebound.ControlPanel.Views;
using Rebound.Core;
using Rebound.Core.IPC;
using Rebound.Core.UI;
using Rebound.Core.UI.Application;
using Rebound.Core.UI.Windowing;
using Rebound.Forge.Engines;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Windows.ApplicationModel.Activation;
using Windows.System;
using Windows.UI;

using WinUIEx;

#pragma warning disable CA1031

namespace Rebound.ControlPanel;

public partial class App : Application, IReboundLegacySupportApp, IReboundPipeClientApp
{
    private object? _validatedItem;
    private Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcher;

    public PipeClient? ReboundPipeClient { get; private set; }

    public static SingleInstanceAppService SingleInstanceAppService { get; } = new("Rebound.ControlPanel", executionAlias: "rebound-controlpanel.exe");

    public string LegacyExecutableName { get; } = "control.exe";

    private readonly LegacyLaunchService _legacyLauncher;

    public App()
    {
        InitializeComponent();
        _legacyLauncher = new(() => MainWindow, CreateMainWindow);
        ReboundPipeClient = _legacyLauncher.PipeClient;
    }

    private static readonly TaskCompletionSource _windowReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static bool WindowReady
    {
        get;
        set
        {
            field = value;
            if (value)
            {
                // This instantly releases anything awaiting the window
                _windowReadyTcs.TrySetResult();
            }
        }
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        _uiDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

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
        SingleInstanceAppService.Launch(); // no args - service reads them from AppInstance itself
    }

    private async void OnSingleInstanceLaunched(object? sender, SingleInstanceLaunchEventArgs e)
    {
        if (LegacyLaunchService.IsNotificationActivation(e)) return;
        try
        {
            // Extract the raw argument string from the activation payload
            var arguments = e.LaunchArguments;

            _validatedItem = ResolveFromArgs(arguments);

            // Set locale
            global::Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = string.Empty;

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
                            throw new InvalidOperationException("Rebound Service Host couldn't be started.");
                        }

                        // Connect to it
                        await ReboundPipeClient.ConnectAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        ReboundLogger.WriteToLog(
                            "Rebound Environment Initialization",
                            "Notifying the user of Rebound Service Host failure.",
                            LogMessageSeverity.Message);
                    }
                });

                ReboundLogger.WriteToLog(
                    "Rebound Environment Initialization",
                    "Initializing the Rebound Service Host watchdog...",
                    LogMessageSeverity.Message);
            }

        DirectStartup:

            // Handle non-launch activation kinds (protocol, file, etc.)
            // directly without going through the legacy/page resolution path
            switch (e.ActivationArguments.Kind)
            {
                case ExtendedActivationKind.Protocol:
                    {
                        var protocol = (IProtocolActivatedEventArgs)e.ActivationArguments.Data;
                        var path = protocol.Uri.LocalPath.Trim('/', '\\');
                        if (string.IsNullOrEmpty(path))
                            path = protocol.Uri.Host.Trim('/', '\\');

                        var resolved = ResolveFromUris(path);
                        if (resolved != null)
                            _validatedItem = resolved;
                        break;
                    }
                case ExtendedActivationKind.File:
                    {
                        var file = (IFileActivatedEventArgs)e.ActivationArguments.Data;
                        await HandleFileActivationAsync(file);
                        return;
                    }
            }

            // Check explicit legacy flag before falling back on unresolved args so "--legacy ..." is stripped properly.
            var legacyPrefix = Variables.LegacyLaunchArgument;
            var legacyTrimmed = legacyPrefix.Trim();
            if (arguments.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase)
                || arguments.Equals(legacyTrimmed, StringComparison.OrdinalIgnoreCase))
            {
                LaunchLegacy(arguments.Length > legacyPrefix.Length
                    ? arguments[legacyPrefix.Length..]
                    : string.Empty);

                return;
            }

            // Legacy launch with no validated item
            if (_validatedItem == null)
            {
                LaunchLegacy(arguments);
                return;
            }

            // AppInstance.Activated fires on an MTA ThreadPool thread; marshal window creation and activation onto the UI thread.
            await EnsureMainWindowOnUiThreadAsync();

            // Launch validated item
            await LaunchPageOrUriAsync(_validatedItem);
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

    private Task EnsureMainWindowOnUiThreadAsync()
    {
        if (_uiDispatcher is null || _uiDispatcher.HasThreadAccess)
        {
            if (MainWindow != null)
                MainWindow.BringToFront();
            else
                CreateMainWindow();

            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_uiDispatcher.TryEnqueue(() =>
        {
            try
            {
                if (MainWindow != null)
                    MainWindow.BringToFront();
                else
                    CreateMainWindow();

                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("Failed to enqueue main window activation on the UI thread."));
        }

        return tcs.Task;
    }

    // This one's definitely gonna be needed for .cpl files
    private static Task HandleFileActivationAsync(IFileActivatedEventArgs args)
    {
        return Task.CompletedTask;
    }

    private static object? ResolveFromArgs(string arguments)
    {
        return SearchArgs(CplItemPairs.CplItems, arguments.Trim());
    }

    private static object? ResolveFromUris(string uri)
    {
        return SearchUris(CplItemPairs.CplItems, uri.Trim());
    }

    private static object? SearchUris(IEnumerable<CplItem> items, string arguments)
    {
        if (string.IsNullOrEmpty(arguments))
            return typeof(HomePage);

        foreach (var item in items)
        {
            if (!string.IsNullOrEmpty(item.PageOpenUri))
            {
                var openUri = item.PageOpenUri.Trim();
                bool isMatch = arguments.Equals(openUri, StringComparison.OrdinalIgnoreCase)
                    || arguments.StartsWith(openUri + "/", StringComparison.OrdinalIgnoreCase);

                if (isMatch)
                {
                    var target = item.Page ?? (object?)item.Uri;
                    if (target != null)
                        return target;
                }
            }

            var result = SearchUris(item.Children, arguments);
            if (result != null)
                return result;
        }
        return null;
    }

    private static object? SearchArgs(IEnumerable<CplItem> items, string arguments)
    {
        foreach (var item in items)
        {
            foreach (var arg in item.Args)
            {
                bool isMatch = string.Equals(
                    arg.Trim(),
                    arguments.Trim(),
                    StringComparison.OrdinalIgnoreCase);

                if (isMatch)
                    return item.Page ?? (object?)item.Uri;
            }

            var result = SearchArgs(item.Children, arguments);
            if (result != null)
                return result;
        }
        return null;
    }

    public static async Task LaunchPageOrUriAsync(object? target)
    {
        // Wait asynchronously until the window is marked ready
        await _windowReadyTcs.Task.ConfigureAwait(true);

        // If it's a type (page), retrieve the root frame from the main window's content and navigate to that page
        if (target is Type pageType)
        {
            if (MainWindow is MainWindow window)
            {
                // No idea why but the thread moves here
                window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (window.RootFrame.Content is RootPage root)
                    {
                        if (root.RootFrame?.Content?.GetType() != pageType)
                        {
                            _ = root.RootFrame?.Navigate(pageType);
                        }
                    }
                });
            }
        }
        // If it's a URI, launch it
        else if (target is string uri)
        {
            await Launcher.LaunchUriAsync(new Uri(uri));
        }
    }

    public void LaunchLegacy(string args)
        => LaunchLegacy(LegacyExecutableName, args);

    public void LaunchLegacy(string executable, string args)
    {
        var trimmedArgs = args?
            .Replace(
                $"\"{Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "control.exe")}\"",
                string.Empty,
                StringComparison.InvariantCultureIgnoreCase);

        _ = _legacyLauncher.LaunchAsync(executable, trimmedArgs ?? string.Empty);
    }

    public static void CreateMainWindow()
    {
        try
        {
            MainWindow = new MainWindow
            {
                PersistenceId = "Rebound.ControlPanel.MainWindow",
                Title = "Control Panel"
            };

            // Default window size
            if (WindowManager.PersistenceStorage?.TryGetValue("Rebound.ControlPanel.MainWindow", out _) != true)
            {
                MainWindow.Width = 1100;
                MainWindow.Height = 720;
                MainWindow.CenterOnScreen();
            }

            // Spawn the window
            MainWindow.Activate();

            // Window properties
            MainWindow.AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            MainWindow.AppWindow.TitleBar.ButtonBackgroundColor =
            MainWindow.AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            MainWindow.AppWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(80, 120, 120, 120);
            MainWindow.AppWindow.TitleBar.ButtonPressedBackgroundColor = Color.FromArgb(40, 120, 120, 120);
            MainWindow.AppWindow?.SetIcon($"{AppContext.BaseDirectory}\\Assets\\ControlPanel.ico");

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
