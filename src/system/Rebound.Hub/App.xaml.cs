// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;
using Rebound.Core;
using Rebound.Core.UI;
using Rebound.Core.UI.Windowing;
using Rebound.Hub.ViewModels;
using Rebound.Hub.Views;
using System;
using System.IO;
using Windows.ApplicationModel.Activation;
using Windows.UI;
using WinUIEx;

namespace Rebound.Hub;

public partial class App : Application
{
    private SingleInstanceAppService SingleInstanceAppService { get; } = new("Rebound.Hub");

    internal static ReboundService ReboundService { get; } = new();

#if STORE_DISTRIBUTION
    internal const string HubIconFileName = "ReboundHubStore.ico";
    internal const string HubIconUri = "ms-appx:///Assets/AppIcons/ReboundHubStore.ico";
#else
    internal const string HubIconFileName = "ReboundHub.ico";
    internal const string HubIconUri = "ms-appx:///Assets/AppIcons/ReboundHub.ico";
#endif

    public App() => InitializeComponent();

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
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

    internal static string? PendingProtocolRoute { get; set; }

    private void OnSingleInstanceLaunched(object? sender, SingleInstanceLaunchEventArgs e)
    {
        var route = ExtractProtocolRoute(e);

        if (MainWindow != null)
        {
            MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                if (MainWindow.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                    presenter.Restore();

                MainWindow.BringToFront();
                MainWindow.Activate();

                if (!string.IsNullOrEmpty(route))
                    NavigateToRoute(route);
            });
        }
        else
        {
            if (!string.IsNullOrEmpty(route))
                PendingProtocolRoute = route;

            CreateMainWindow();
        }
    }

    private static string? ExtractProtocolRoute(SingleInstanceLaunchEventArgs e)
    {
        if (e.ActivationArguments.Kind != ExtendedActivationKind.Protocol ||
            e.ActivationArguments.Data is not IProtocolActivatedEventArgs protocolArgs ||
            protocolArgs.Uri is null)
        {
            return null;
        }

        var uri = protocolArgs.Uri;
        var host = uri.Host?.Trim('/') ?? string.Empty;
        var path = uri.AbsolutePath?.Trim('/') ?? string.Empty;

        if (string.IsNullOrEmpty(host))
            return path;

        return string.IsNullOrEmpty(path) ? host : $"{host}/{path}";
    }

    private static void NavigateToRoute(string route)
    {
        var shellPage = (MainWindow as global::Rebound.Hub.MainWindow)?.RootFrame.Content as ShellPage
            ?? (MainWindow?.Content as Frame)?.Content as ShellPage;

        if (shellPage is not null)
        {
            PendingProtocolRoute = null;
            shellPage.NavigateByRoute(route);
        }
        else
        {
            PendingProtocolRoute = route;
        }
    }

    public static void CreateMainWindow()
    {
        MainWindow = new MainWindow()
        {
            MinWidth = 440,
            MinHeight = 400,
            PersistenceId = "Rebound.Hub.MainWindow",
            Title = "Rebound Hub"
        };

        // Default window size
        if (WindowManager.PersistenceStorage?.TryGetValue("Rebound.Hub.MainWindow", out _) != true)
        {
            MainWindow.Width = 1400;
            MainWindow.Height = 800;
        }

        // Window properties
        MainWindow.AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        MainWindow.AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        MainWindow.AppWindow.TitleBar.ButtonBackgroundColor =
        MainWindow.AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        MainWindow.AppWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(80, 120, 120, 120);
        MainWindow.AppWindow.TitleBar.ButtonPressedBackgroundColor = Color.FromArgb(40, 120, 120, 120);
        MainWindow.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcons", HubIconFileName));
        MainWindow.Show();

        ReboundWindowBackdrop.Register(MainWindow);
        ReboundWindowTheme.Register(MainWindow);
    }

    public static WindowEx? MainWindow { get; set; }
}