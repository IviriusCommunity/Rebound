// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using DesktopFlyouts;

using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Rebound.Core;
using Rebound.Core.IPC;
using Rebound.Core.Settings;
using Rebound.Core.SystemInformation.Hardware;
using Rebound.Core.UI;
using Rebound.Core.UI.Windowing;
using Rebound.Forge.Engines;
using Rebound.Shell.Run;
using Rebound.Shell.Views;

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Windows.Graphics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

using WinUIEx;

namespace Rebound.Shell;

public partial class App : Application
{
    private SingleInstanceAppService SingleInstanceAppService { get; } = new("Rebound.Shell");

    private PipeHost? ShellActionsPipeServer;

    public App()
    {
        InitializeComponent();
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
    }

    private DispatcherQueue? _dispatcher;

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

    private async void OnSingleInstanceLaunched(object? sender, SingleInstanceLaunchEventArgs e)
    {
        if (e.IsFirstLaunch)
        {
            _dispatcher = DispatcherQueue.GetForCurrentThread();

            TrayIcon = new SystemTrayIcon(
                iconPath: Path.Combine(AppContext.BaseDirectory, "Assets", "ReboundShell.ico"),
                tooltip: "Rebound Shell - Running",
                id: new Guid("edf9cd6e-7600-4c19-a246-a630ff773bda"));
            TrayIcon.Show();

            var colorPickerTestWindow = new WindowEx()
            {
                Title = "Color Picker Test",
                Width = 400,
                Height = 610,
                IsMaximizable = false,
                IsMinimizable = false,
                IsResizable = false,
                IsShownInSwitchers = false,
                Content = new ColorPickerDialog()
            };
            colorPickerTestWindow.Show();
            colorPickerTestWindow.ExtendsContentIntoTitleBar = true;

            try
            {
                RunFlyout = new()
                {
                    ActivationMode = DesktopFlyoutActivationMode.Activate,
                    IsSwipeToDismissEnabled = true
                };
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "Rebound Shell",
                    "Failed to initialize the Run flyout; the Run window will be used.",
                    LogMessageSeverity.Error,
                    ex);
            }

            var ipcThread = new Thread(() =>
            {
                try
                {
                    ShellActionsPipeServer = new PipeHost(
                        "REBOUND_SHELL_ACTIONS",
                        AccessLevel.Everyone);
                    ShellActionsPipeServer.MessageReceived += ShellActionsPipeServer_MessageReceived;
                    _ = ShellActionsPipeServer.StartAsync();
                }
                catch (Exception ex)
                {
                    ReboundLogger.WriteToLog(
                        "Rebound Shell IPC",
                        "Failed to start shell actions IPC server.",
                        LogMessageSeverity.Error,
                        ex);
                }
            })
            {
                Name = "IPC Thread",
                IsBackground = true
            };
            ipcThread.SetApartmentState(ApartmentState.STA);
            ipcThread.Start();

            _ = Task.Run(() =>
            {
                try
                {
                    var started = ServiceHostEngine.StartServiceHost();
                    if (!started)
                    {
                        ReboundLogger.WriteToLog(
                            "Rebound Environment Initialization",
                            "Could not initialize Rebound Service Host.",
                            LogMessageSeverity.Error);
                    }
                }
                catch (Exception ex)
                {
                    ReboundLogger.WriteToLog(
                        "Rebound Environment Initialization",
                        "Failed to start Rebound Service Host.",
                        LogMessageSeverity.Error,
                        ex);
                }
            });
        }
    }

    private void ShellActionsPipeServer_MessageReceived(object? sender, HostMessageReceivedEventArgs args)
    {
        if (args.Message.StartsWith("RUN_DIALOG",
            StringComparison.OrdinalIgnoreCase))
            ShowRunWindow();
    }

    private enum ActiveRunUi
    {
        None,
        Flyout,
        Window
    }

    private static ActiveRunUi _activeRunUi = ActiveRunUi.None;
    private static int _runFlyoutFocusSequence;

    public void ShowRunWindow()
    {
        _dispatcher?.TryEnqueue(() =>
        {
            if (RunFlyout is not null && SettingsManager.GetValue("UseRunFlyout", "rshell", true))
            {
                try
                {
                    if (RunWindow != null)
                    {
                        RunWindow.Close();
                    }

                    if (RunFlyout.IsOpen)
                    {
                        _activeRunUi = ActiveRunUi.Flyout;
                        BringFlyoutToForeground();
                        FocusFlyoutInputBox(waitForReveal: false);
                        return;
                    }

                    var runPage = GetFlyoutRunPage();
                    runPage?.PrepareForDisplay();

                    // Anchor to the work area's left edge so the flyout sits in its bottom-left corner.
                    // InWorkArea uses the raw work area, which an auto-hide taskbar covers when revealed.
                    TerraFX.Interop.Windows.POINT cursor = default;
                    unsafe { TerraFX.Interop.Windows.Windows.GetCursorPos(&cursor); }
                    var workArea = Display.GetDisplayWorkAreaAtPoint(cursor);

                    RunFlyout.Show(
                        DesktopFlyoutPosition.ForAnchor(
                            System.Drawing.Rectangle.FromLTRB(workArea.left, workArea.top, workArea.left, workArea.bottom),
                            DesktopFlyoutAnchorSide.Right,
                            DesktopFlyoutAnchorAlignment.End,
                            DesktopFlyoutPopupDirection.LeftToRight));

                    _activeRunUi = ActiveRunUi.Flyout;
                    BringFlyoutToForeground();
                    FocusFlyoutInputBox(waitForReveal: true);
                    return;
                }
                catch (Exception ex)
                {
                    ReboundLogger.WriteToLog(
                        "Rebound Shell",
                        "Failed to open the Run flyout; opening the Run window instead.",
                        LogMessageSeverity.Error,
                        ex);
                }
            }
            unsafe
            {
                if (RunFlyout?.IsOpen == true)
                {
                    RunFlyout.Hide();
                }

                if (RunWindow != null)
                {
                    _activeRunUi = ActiveRunUi.Window;
                    ((RunWindow.Content as Frame)?.Content as RunWindow)?.PrepareForDisplay();
                    BringToForeground(new(RunWindow.GetWindowHandle()));
                    RunWindow.BringToFront();
                    ScheduleInputFocus((RunWindow.Content as Frame)?.Content as RunWindow);
                }
                else
                {
                    RunWindow = new()
                    {
                        Title = "Run",
                        IsMaximizable = false,
                        IsMinimizable = false,
                        IsResizable = false
                    };

                    var hwnd = RunWindow.GetWindowHandle();
                    var workArea = Display.GetDisplayWorkArea(new((void*)hwnd));

                    float scale = HwndExtensions.GetDpiForWindow(hwnd) / 96f;

                    const int width = 450;
                    const int height = 240;
                    const int margin = 25;

                    RunWindow.AppWindow?.MoveAndResize(
                        new RectInt32(
                            (int)((workArea.left / scale + margin) * scale),
                            (int)((workArea.bottom / scale - height - margin) * scale),
                            (int)(width * scale),
                            (int)(height * scale)));

                    RunWindow.AppWindow?.SetIcon($"{AppContext.BaseDirectory}\\Assets\\Applets\\RunBox.ico");
                    RunWindow.AppWindow?.TitleBar.ExtendsContentIntoTitleBar = true;
                    RunWindow.AppWindow?.TitleBar.ButtonBackgroundColor = Colors.Transparent;
                    RunWindow.AppWindow?.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                    var frame = new Frame();
                    frame.Navigate(typeof(RunWindow));
                    RunWindow.Content = frame;

                    void OnRunWindowActivated(object sender, WindowActivatedEventArgs args)
                    {
                        if (args.WindowActivationState == WindowActivationState.Deactivated)
                            return;

                        if (RunWindow != null)
                            RunWindow.Activated -= OnRunWindowActivated;

                        ScheduleInputFocus(frame.Content as RunWindow);
                    }

                    RunWindow.Activated += OnRunWindowActivated;
                    RunWindow.Closed += (s, e) =>
                    {
                        if (_activeRunUi == ActiveRunUi.Window)
                            _activeRunUi = ActiveRunUi.None;
                        RunWindow = null;
                    };
                    RunWindow.SystemBackdrop = new TransparentTintBackdrop();
                    _activeRunUi = ActiveRunUi.Window;

                    ReboundWindowBackdrop.Register(RunWindow);
                    ReboundWindowTheme.Register(RunWindow);
                    RunWindow.Show();
                    BringToForeground(new(RunWindow.GetWindowHandle()));
                    RunWindow.BringToFront();
                }
            }
        });
    }

    private static RunWindow? GetFlyoutRunPage()
        => RunFlyout?.RunPage;

    private static void BringFlyoutToForeground()
    {
        if (RunFlyout?.XamlRoot?.ContentIslandEnvironment is not { } islandEnv)
            return;

        var appWindow = AppWindow.GetFromWindowId(islandEnv.AppWindowId);
        BringToForeground(new(Win32Interop.GetWindowFromWindowId(appWindow.Id)));
        appWindow.MoveInZOrderAtTop();
    }

    private void FocusFlyoutInputBox(bool waitForReveal)
    {
        var sequence = Interlocked.Increment(ref _runFlyoutFocusSequence);
        if (!waitForReveal)
        {
            ScheduleInputFocus(GetFlyoutRunPage());
            return;
        }

        // DesktopFlyout plays a ~250-300 ms reveal animation; focusing earlier loses focus once reveal completes.
        _ = FocusFlyoutAfterRevealAsync(sequence);
    }

    private async Task FocusFlyoutAfterRevealAsync(int sequence)
    {
        try
        {
            await Task.Delay(300).ConfigureAwait(false);
            if (Volatile.Read(ref _runFlyoutFocusSequence) != sequence)
                return;

            _dispatcher?.TryEnqueue(() =>
            {
                if (Volatile.Read(ref _runFlyoutFocusSequence) != sequence
                    || _activeRunUi != ActiveRunUi.Flyout
                    || RunFlyout?.IsOpen != true)
                {
                    return;
                }

                ScheduleInputFocus(GetFlyoutRunPage());
            });
        }
        catch
        {
        }
    }

    private void ScheduleInputFocus(RunWindow? runPage)
    {
        if (runPage == null)
            return;

        if (!runPage.IsLoaded)
        {
            void OnLoaded(object sender, RoutedEventArgs e)
            {
                runPage.Loaded -= OnLoaded;
                ScheduleInputFocus(runPage);
            }

            runPage.Loaded += OnLoaded;
            return;
        }

        _dispatcher?.TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                if (runPage.FocusInputBox())
                    return;

                // Minimal fallback if window/island activation finishes a frame after Show()
                await Task.Delay(50).ConfigureAwait(true);
                runPage.FocusInputBox();
            }
            catch
            {
            }
        });
    }

    private static void BringToForeground(HWND hwnd)
    {
        PInvoke.AllowSetForegroundWindow((uint)Environment.ProcessId);
        PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_RESTORE);
        PInvoke.SetForegroundWindow(hwnd);
    }

    public static void CloseRunWindow()
    {
        Interlocked.Increment(ref _runFlyoutFocusSequence);

        switch (_activeRunUi)
        {
            case ActiveRunUi.Flyout:
                RunFlyout?.Hide();
                _activeRunUi = ActiveRunUi.None;
                break;
            case ActiveRunUi.Window:
                RunWindow?.Close();
                _activeRunUi = ActiveRunUi.None;
                break;
            default:
                if (RunFlyout?.IsOpen == true)
                    RunFlyout.Hide();
                RunWindow?.Close();
                break;
        }
    }

    public static WindowEx? RunWindow { get; set; }

    public static RunFlyout? RunFlyout { get; set; }
}
