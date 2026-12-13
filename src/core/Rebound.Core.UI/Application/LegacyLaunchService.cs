// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Rebound.Core.IPC;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using Windows.ApplicationModel.Resources;
using WinUIEx;

namespace Rebound.Core.UI.Application;

/// <summary>Client-side launch feedback. Elevation is requested only after an explicit user action.</summary>
public sealed class LegacyLaunchService : IDisposable
{
    private readonly LegacyLaunchBrokerClient _broker = new();
    private readonly LegacyLaunchRetryStore _retries = new();
    private readonly DispatcherQueue _dispatcher;
    private readonly Func<WindowEx?> _getWindow;
    private readonly Action _createWindow;
    private readonly SemaphoreSlim _dialogs = new(1, 1);
    private bool _registered;
    private volatile bool _disposed;

    public PipeClient PipeClient => _broker.PipeClient;

    public LegacyLaunchService(Func<WindowEx?> getWindow, Action createWindow)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread() ?? throw new InvalidOperationException("A UI dispatcher is required.");
        _getWindow = getWindow;
        _createWindow = createWindow;
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return;
        try
        {
            // Register before AppInstance.GetActivatedEventArgs, including COM activation.
            AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception ex)
        {
            AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
            ReboundLogger.WriteToLog("Legacy notifications", "Notification registration failed; using in-app feedback.", LogMessageSeverity.Warning, ex);
        }
    }

    public static bool IsNotificationActivation(SingleInstanceLaunchEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.ActivationArguments.Kind == ExtendedActivationKind.AppNotification;
    }

    public async Task LaunchAsync(string executable, string arguments)
    {
        var id = Guid.NewGuid();
        LegacyLaunchRequest? request = null;
        try
        {
            if (!LegacyLaunchRequest.TryCreate(executable, arguments, out request))
            {
                Present(new(id, 5), new(executable, arguments));
                return;
            }
            using var currentProcess = Process.GetCurrentProcess();
            var currentSessionId = currentProcess.SessionId;
            var processes = Process.GetProcessesByName("Rebound.ServiceHost");
            bool hasHost = false;
            foreach (var process in processes)
            {
                try
                {
                    if (!hasHost && process.SessionId == currentSessionId)
                        hasHost = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            if (hasHost)
            {
                var result = await _broker.LaunchAsync(request!).ConfigureAwait(false);
                if (!result.Succeeded) Present(result, request!);
            }
            else
            {
                // Preserve undocked operation. A failed/uncertain broker request
                // is never retried automatically, which could launch it twice.
                using var process = Process.Start(new ProcessStartInfo(request!.ExecutablePath, request.Arguments)
                {
                    UseShellExecute = true,
                    WorkingDirectory = System.Environment.GetFolderPath(System.Environment.SpecialFolder.System)
                });
            }
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog("Legacy launch", "Client launch failed.", LogMessageSeverity.Error, ex);
            Present(new(id, ex is Win32Exception native ? native.NativeErrorCode : 1460), request ?? new(executable, arguments));
        }
    }

    private static string Text(string key) => ResourceLoader.GetForViewIndependentUse("Rebound.Core.UI/LegacyLaunch").GetString(key);

    private static string Title(LegacyLaunchRequest request) =>
        string.Format(CultureInfo.CurrentCulture, Text("FailedTitle"), Path.GetFileName(request.ExecutablePath));

    private void Present(LegacyLaunchResult result, LegacyLaunchRequest request) =>
        _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (result.ErrorCode == 1223)
                {
                    await ShowDialogAsync(Text("CanceledTitle"), Text("CanceledMessage"), null);
                    return;
                }
                _retries.Remember(result, request);
                string message = result.RequiresElevation ? Text("ElevationRequired") :
                    string.Format(CultureInfo.CurrentCulture, Text("FailedMessage"), result.ErrorCode);
                bool notified = false;
                if (_registered)
                {
                    try
                    {
                        if (AppNotificationManager.Default.Setting == AppNotificationSetting.Enabled)
                        {
                            var builder = new AppNotificationBuilder()
                                .AddArgument("action", "open")
                                .AddText(Title(request)).AddText(message);
                            if (result.RequiresElevation)
                                builder.AddButton(new AppNotificationButton(Text("RetryAsAdministrator"))
                                    .AddArgument("action", "retry").AddArgument("request", result.RequestId.ToString("N")));
                            var notification = builder.BuildNotification();
                            notification.Tag = result.RequestId.ToString("N");
                            notification.Group = "legacy-launch";
                            notification.Expiration = DateTimeOffset.UtcNow.AddMinutes(5);
                            AppNotificationManager.Default.Show(notification);
                            notified = notification.Id != 0;
                        }
                    }
                    catch (Exception ex)
                    {
                        ReboundLogger.WriteToLog("Legacy notifications", "Notification failed; using in-app feedback.", LogMessageSeverity.Warning, ex);
                    }
                }
                if (!notified)
                    await ShowDialogAsync(Title(request), message, result.RequiresElevation ? result.RequestId : null);
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog("Legacy feedback", "Could not present launch feedback.", LogMessageSeverity.Error, ex);
            }
        });

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (!args.Arguments.TryGetValue("action", out var action)) return;
        _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (action == "retry" && args.Arguments.TryGetValue("request", out var value) && Guid.TryParseExact(value, "N", out var id))
                    await RetryElevatedAsync(id);
                else if (action == "open") EnsureWindow().BringToFront();
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog("Legacy feedback", "Notification action failed.", LogMessageSeverity.Error, ex);
            }
        });
    }

    private WindowEx EnsureWindow()
    {
        if (_getWindow() is null) _createWindow();
        return _getWindow() ?? throw new InvalidOperationException("The client window is unavailable.");
    }

    private async Task ShowDialogAsync(string title, string message, Guid? retry)
    {
        if (_disposed) return;

        ContentDialogResult result;
        try
        {
            await _dialogs.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed) return;
            var window = EnsureWindow();
            window.BringToFront();
            var content = (FrameworkElement)window.Content;
            if (content.XamlRoot is null)
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                RoutedEventHandler? loaded = null;
                loaded = (_, _) => { content.Loaded -= loaded; ready.TrySetResult(); };
                content.Loaded += loaded;
                try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                finally { content.Loaded -= loaded; }
            }
            result = await new ContentDialog
            {
                Title = title, Content = message, XamlRoot = content.XamlRoot,
                PrimaryButtonText = retry is null ? string.Empty : Text("RetryAsAdministrator"),
                CloseButtonText = Text("Close"), DefaultButton = ContentDialogButton.Close
            }.ShowAsync();
        }
        finally
        {
            try { _dialogs.Release(); }
            catch (ObjectDisposedException) { }
        }
        if (result == ContentDialogResult.Primary && retry is not null) await RetryElevatedAsync(retry.Value);
    }

    private async Task RetryElevatedAsync(Guid id)
    {
        // A guessed, expired, replayed or post-restart notification cannot select
        // an executable. Only the original in-memory request can be consumed.
        if (!_retries.TryTake(id, out var request))
        {
            await ShowDialogAsync(Text("ExpiredTitle"), Text("ExpiredMessage"), null);
            return;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo(request!.ExecutablePath, request.Arguments)
            {
                UseShellExecute = true, Verb = "runas",
                WorkingDirectory = System.Environment.GetFolderPath(System.Environment.SpecialFolder.System)
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            await ShowDialogAsync(Text("CanceledTitle"), Text("CanceledMessage"), null);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog("Legacy launch", "Elevated retry failed.", LogMessageSeverity.Error, ex);
            await ShowDialogAsync(Title(request!), string.Format(CultureInfo.CurrentCulture, Text("FailedMessage"),
                ex is Win32Exception native ? native.NativeErrorCode : 5), null);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_registered)
        {
            AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
            AppNotificationManager.Default.Unregister();
            _registered = false;
        }
        _broker.Dispose();
        _dialogs.Dispose();
    }
}
