// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.BadgeNotifications;

using Rebound.Core;
using Rebound.Core.Settings;
using Rebound.Core.UI;
using Rebound.Forge;
using Rebound.Forge.Engines;
using Rebound.Forge.Mods;
using Rebound.Hub.Cards;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Windows.ApplicationModel.DataTransfer;
using Windows.System;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Hub.ViewModels;

internal partial class ReboundService : ObservableObject
{
    public ObservableCollection<LinkCard> LinkCards { get; } =
    [
        new LinkCard
        {
            Title = LocalizedResource.GetLocalizedString("CardGetStartedTitle"),
            Description = LocalizedResource.GetLocalizedString("CardGetStartedDesc"),
            IconPath = "/Assets/Glyphs/DesktopVerify.ico",
            Link = "https://www.youtube.com/watch?v=Ut7WfF-Q4e8"
        },
        new LinkCard
        {
            Title = LocalizedResource.GetLocalizedString("CardWinUIAppsTitle"),
            Description = LocalizedResource.GetLocalizedString("CardWinUIAppsDesc"),
            IconPath = "/Assets/Glyphs/WinUI.png",
            Link = "https://learn.microsoft.com/en-us/windows/apps/winui/winui3/"
        },
        new LinkCard
        {
            Title = LocalizedResource.GetLocalizedString("CardWindowsUpdatesTitle"),
            Description = LocalizedResource.GetLocalizedString("CardWindowsUpdatesDesc"),
            IconPath = "/Assets/Glyphs/Update.ico",
            Link = "https://support.microsoft.com/en-us/windows/install-windows-updates-3c5ae7fc-9fb6-9af1-1984-b5e0412c556a"
        },
        new LinkCard
        {
            Title = LocalizedResource.GetLocalizedString("CardReboundUpdatesTitle"),
            Description = LocalizedResource.GetLocalizedString("CardReboundUpdatesDesc"),
            IconPath = "/Assets/Glyphs/Restart.ico",
            Link = "https://ivirius.com/rebound"
        },
        new LinkCard
        {
            Title = "GitHub",
            Description = LocalizedResource.GetLocalizedString("CardGitHubDesc"),
            IconPath = "/Assets/Glyphs/GitHub.png",
            Link = "https://github.com/IviriusCommunity/Rebound"
        }
    ];

    [ObservableProperty] public partial bool IsReboundEnabled { get; set; }
    [ObservableProperty] public partial bool IsUpdateAvailable { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; } = true;
    [ObservableProperty] public partial string VersionText { get; set; } = "";
    [ObservableProperty] public partial string CurrentVersion { get; set; } = "";
    [ObservableProperty] public partial bool HasSideloadedMods { get; set; }

    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly SemaphoreSlim _dialogLock = new(1, 1);
    private readonly object _startupGate = new();
    private readonly object _handlerGate = new();
    private Task? _startupTask;
    private bool _isInitialized;
    private bool _autoRepairCompleted;

    internal SemaphoreSlim DialogLock => _dialogLock;

    private static void RunOnUiThread(Action action)
    {
        App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "Rebound Service",
                    "UI thread dispatch failed.",
                    LogMessageSeverity.Error,
                    ex);
            }
        });
    }

    private static Task FlushUiThreadAsync()
    {
        var dispatcher = App.MainWindow?.DispatcherQueue;
        if (dispatcher is null)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() => tcs.TrySetResult()))
            return Task.CompletedTask;

        return tcs.Task;
    }

    public Task EnsureInitializedAsync()
    {
        lock (_startupGate)
        {
            if (_startupTask is null || _startupTask.IsFaulted || _startupTask.IsCanceled)
                _startupTask = RunStartupAsync();

            return _startupTask;
        }
    }

    private async Task RunStartupAsync()
    {
        AttachConfirmationHandlers();
        await LoadModsStatesAsync().ConfigureAwait(false);
        await InitializeAsync().ConfigureAwait(false);
        await CheckForUpdatesAsync().ConfigureAwait(false);
    }

    public Task LoadModsStatesAsync() => LoadModsStatesCoreAsync(manageLoadingState: true);

    private async Task<bool> LoadModsStatesCoreAsync(bool manageLoadingState)
    {
        await _initializationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (manageLoadingState)
                RunOnUiThread(() => IsLoading = true);

            if (Catalog.MandatoryMods == null || Catalog.Mods == null)
            {
                RunOnUiThread(() =>
                {
                    if (manageLoadingState)
                        IsLoading = false;
                    IsReboundEnabled = false;
                });
                return false;
            }

            // Execute blocking cog integrity probes on background threads; Mod posts property updates to UI.
            var mandatoryResults = await Task.WhenAll(
                Catalog.MandatoryMods.Select(mod => Task.Run(mod.UpdateIntegrityAsync)))
                .ConfigureAwait(false);

            bool enabled = mandatoryResults.All(r => r.Installed && r.Intact);

            await Task.WhenAll(
                Catalog.Mods.Select(mod => Task.Run(mod.UpdateIntegrityAsync)))
                .ConfigureAwait(false);

            var hasSideloaded = Catalog.SideloadedMods?.Count > 0;

            RunOnUiThread(() =>
            {
                IsReboundEnabled = enabled;
                HasSideloadedMods = hasSideloaded;
                if (manageLoadingState)
                    IsLoading = false;
            });

            await FlushUiThreadAsync().ConfigureAwait(false);

            _isInitialized = true;
            return enabled;
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "Failed to load mod states.",
                LogMessageSeverity.Error,
                ex);

            RunOnUiThread(() =>
            {
                if (manageLoadingState)
                    IsLoading = false;
                IsReboundEnabled = false;
            });
            return false;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private void AttachConfirmationHandlers()
    {
        lock (_handlerGate)
        {
            if (Catalog.MandatoryMods != null)
            {
                foreach (var mod in Catalog.MandatoryMods)
                {
                    mod.OnConfirmationRequested -= Mod_OnConfirmationRequested;
                    mod.OnConfirmationRequested += Mod_OnConfirmationRequested;
                }
            }

            if (Catalog.Mods != null)
            {
                foreach (var mod in Catalog.Mods)
                {
                    mod.OnConfirmationRequested -= Mod_OnConfirmationRequested;
                    mod.OnConfirmationRequested += Mod_OnConfirmationRequested;
                }
            }

            if (Catalog.SideloadedMods != null)
            {
                foreach (var mod in Catalog.SideloadedMods)
                {
                    mod.OnConfirmationRequested -= Mod_OnConfirmationRequested;
                    mod.OnConfirmationRequested += Mod_OnConfirmationRequested;
                }
            }
        }
    }

    public async Task InitializeAsync()
    {
        if (!_isInitialized)
            return;

        // Subscribe confirmation handlers once before any repair runs so prompts never hang.
        AttachConfirmationHandlers();

        if (_autoRepairCompleted)
            return;

        await _operationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_autoRepairCompleted)
                return;

            _autoRepairCompleted = true;

            if (Catalog.MandatoryMods == null)
                return;

            var isReboundInstalled = await Task.Run(ReboundPresenceEngine.IsReboundInstalledAsync).ConfigureAwait(false);
            if (!isReboundInstalled)
                return;

            var modsToRepair = Catalog.MandatoryMods
                .Where(mod => !mod.IsIntact || !mod.IsInstalled)
                .ToList();

            if (modsToRepair.Count == 0)
                return;

            RunOnUiThread(() => IsLoading = true);

            foreach (var mod in modsToRepair)
            {
                try
                {
                    await mod.RepairAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ReboundLogger.WriteToLog(
                        "Rebound Service",
                        $"Auto-repair failed for mandatory mod {mod.Name}.",
                        LogMessageSeverity.Error,
                        ex);
                }
            }

            await LoadModsStatesCoreAsync(manageLoadingState: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "InitializeAsync failed.",
                LogMessageSeverity.Error,
                ex);
        }
        finally
        {
            RunOnUiThread(() => IsLoading = false);
            _operationLock.Release();
        }
    }

    public async Task CheckForUpdatesAsync()
    {
        bool updateAvailable = false;

        try
        {
            var isInstalled = await Task.Run(ReboundPresenceEngine.IsReboundInstalledAsync).ConfigureAwait(false);

            if (isInstalled)
            {
                if (File.Exists(Variables.ReboundCurrentVersionFile))
                {
                    var version = (await File.ReadAllTextAsync(Variables.ReboundCurrentVersionFile).ConfigureAwait(false)).Trim();

                    updateAvailable = !string.Equals(Variables.ReboundVersion, version, StringComparison.Ordinal);
                    var versionText = LocalizedResource.GetLocalizedStringFromTemplate("VersionTextCurrentNew", version, Variables.ReboundVersion);

                    RunOnUiThread(() =>
                    {
                        CurrentVersion = version;
                        IsUpdateAvailable = updateAvailable;
                        VersionText = versionText;
                    });

                    ReboundLogger.WriteToLog(
                        "Rebound Service",
                        updateAvailable
                            ? $"Update available: {version} -> {Variables.ReboundVersion}"
                            : "Already on latest version, no update needed.");
                }
                else
                {
                    Directory.CreateDirectory(Variables.ReboundDataFolder);
                    await File.WriteAllTextAsync(Variables.ReboundCurrentVersionFile, Variables.ReboundVersion).ConfigureAwait(false);

                    RunOnUiThread(() =>
                    {
                        CurrentVersion = Variables.ReboundVersion;
                        IsUpdateAvailable = false;
                        VersionText = string.Empty;
                    });

                    ReboundLogger.WriteToLog(
                        "Rebound Service",
                        $"Version file missing on existing install; wrote current version: {Variables.ReboundVersion}");
                }
            }
            else
            {
                Directory.CreateDirectory(Variables.ReboundDataFolder);

                if (!File.Exists(Variables.ReboundCurrentVersionFile))
                {
                    ReboundLogger.WriteToLog(
                        "Rebound Service",
                        "Version file not found, creating new version file...");

                    await File.WriteAllTextAsync(Variables.ReboundCurrentVersionFile, Variables.ReboundVersion).ConfigureAwait(false);
                }

                RunOnUiThread(() =>
                {
                    CurrentVersion = Variables.ReboundVersion;
                    IsUpdateAvailable = false;
                    VersionText = string.Empty;
                });

                ReboundLogger.WriteToLog(
                    "Rebound Service",
                    "Treating as fresh install, no update available.");
            }

            ReboundLogger.WriteToLog(
                "Rebound Service",
                "Update check completed successfully.");
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "Update check failed with exception.",
                LogMessageSeverity.Error,
                ex);

            updateAvailable = false;

            RunOnUiThread(() =>
            {
                IsUpdateAvailable = false;
                VersionText = LocalizedResource.GetLocalizedString("VersionCheckFailed");
            });

            ReboundLogger.WriteToLog(
                "Rebound Service",
                "Set IsUpdateAvailable to false due to error.");
        }

        RunOnUiThread(() =>
        {
            try
            {
                if (updateAvailable)
                    BadgeNotificationManager.Current.SetBadgeAsGlyph(BadgeNotificationGlyph.Away);
                else
                    BadgeNotificationManager.Current.ClearBadge();
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "Rebound Service",
                    "Failed to update badge notification.",
                    LogMessageSeverity.Warning,
                    ex);
            }
        });
    }

    [RelayCommand]
    public static void CopyReboundHubVersion()
    {
        var package = new DataPackage();
        package.SetText(Variables.ReboundVersion);
        Clipboard.SetContent(package);
    }

    [RelayCommand]
    public static async Task CopyInstalledReboundVersionAsync()
    {
        try
        {
            if (File.Exists(Variables.ReboundCurrentVersionFile))
            {
                var version = (await File.ReadAllTextAsync(Variables.ReboundCurrentVersionFile).ConfigureAwait(true)).Trim();

                var package = new DataPackage();
                package.SetText(version);
                Clipboard.SetContent(package);
            }
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "Failed to copy installed Rebound version.",
                LogMessageSeverity.Error,
                ex);
        }
    }

    [RelayCommand]
    public async Task InstallTemplateAsync(string templStr)
    {
        await _operationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            RunOnUiThread(() => IsLoading = true);

            if (Catalog.Mods == null)
                return;

            // Uninstall only installed or partially-installed mods
            foreach (var mod in Catalog.Mods)
            {
                if (mod.IsInstalled || !mod.IsIntact)
                    await mod.UninstallAsync().ConfigureAwait(false);
            }

            // Parse input to template enum
            var template = templStr switch
            {
                "Basic" => InstallationTemplate.Basic,
                "Recommended" => InstallationTemplate.Recommended,
                "Complete" => InstallationTemplate.Complete,
                "Extras" => InstallationTemplate.Extras,
                _ => InstallationTemplate.Basic
            };

            // Define hierarchy of templates included per selected template
            HashSet<InstallationTemplate> includedTemplates = template switch
            {
                InstallationTemplate.Basic => [InstallationTemplate.Basic],
                InstallationTemplate.Recommended => [InstallationTemplate.Basic, InstallationTemplate.Recommended],
                InstallationTemplate.Complete => [InstallationTemplate.Basic, InstallationTemplate.Recommended, InstallationTemplate.Complete],
                InstallationTemplate.Extras => [InstallationTemplate.Basic, InstallationTemplate.Recommended, InstallationTemplate.Complete, InstallationTemplate.Extras],
                _ => [InstallationTemplate.Basic]
            };

            // Filter mods that match included templates and install them
            foreach (var mod in Catalog.Mods.Where(m => includedTemplates.Contains(m.PreferredInstallationTemplate)))
            {
                await mod.InstallAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await LoadModsStatesCoreAsync(manageLoadingState: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                $"InstallTemplateAsync failed for '{templStr}'.",
                LogMessageSeverity.Error,
                ex);
        }
        finally
        {
            RunOnUiThread(() => IsLoading = false);
            _operationLock.Release();
        }
    }

    [RelayCommand]
    public async Task UpdateOrRepairAllAsync()
    {
        await _operationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            RunOnUiThread(() => IsLoading = true);

            ReboundLogger.WriteToLog(
                "Rebound Service",
                "Starting UpdateOrRepairAllAsync");

            bool allSucceeded = true;

            // Mandatory mods must run before optional mods in catalog order
            if (Catalog.MandatoryMods != null)
            {
                foreach (var m in Catalog.MandatoryMods)
                {
                    try
                    {
                        await m.InstallAsync(CancellationToken.None).ConfigureAwait(false);
                        var (installed, intact) = await Task.Run(m.UpdateIntegrityAsync).ConfigureAwait(false);
                        if (!installed || !intact)
                            allSucceeded = false;
                    }
                    catch (Exception ex)
                    {
                        allSucceeded = false;
                        ReboundLogger.WriteToLog(
                            "Rebound Service",
                            $"Update failed for mandatory mod {m.Name}",
                            LogMessageSeverity.Error,
                            ex);
                    }
                }
            }

            // Reinstall currently installed or corrupt optional mods after mandatory mods succeed
            if (Catalog.Mods != null)
            {
                var installedMods = Catalog.Mods
                    .Where(m => m.IsInstalled || !m.IsIntact)
                    .ToList();

                foreach (var m in installedMods)
                {
                    try
                    {
                        await m.UninstallAsync().ConfigureAwait(false);
                        await m.InstallAsync(CancellationToken.None).ConfigureAwait(false);
                        var (installed, intact) = await Task.Run(m.UpdateIntegrityAsync).ConfigureAwait(false);
                        if (!installed || !intact)
                            allSucceeded = false;
                    }
                    catch (Exception ex)
                    {
                        allSucceeded = false;
                        ReboundLogger.WriteToLog(
                            "Rebound Service",
                            $"Update failed for {m.Name}",
                            LogMessageSeverity.Error,
                            ex);
                    }
                }
            }

            await LoadModsStatesCoreAsync(manageLoadingState: false).ConfigureAwait(false);

            if (allSucceeded)
            {
                Directory.CreateDirectory(Variables.ReboundDataFolder);
                await File.WriteAllTextAsync(Variables.ReboundCurrentVersionFile, Variables.ReboundVersion).ConfigureAwait(false);
            }
            else
            {
                ReboundLogger.WriteToLog(
                    "Rebound Service",
                    "One or more mods failed during UpdateOrRepairAllAsync; version file was not updated.",
                    LogMessageSeverity.Warning);
            }

            await CheckForUpdatesAsync().ConfigureAwait(false);

            ReboundLogger.WriteToLog(
                "Rebound Service",
                "UpdateOrRepairAllAsync completed");
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "UpdateOrRepairAllAsync failed",
                LogMessageSeverity.Error,
                ex);
        }
        finally
        {
            RunOnUiThread(() => IsLoading = false);
            _operationLock.Release();
        }
    }

    [RelayCommand]
    public static async Task ViewLogFileAsync()
    {
        try
        {
            await Launcher.LaunchUriAsync(new(Variables.ReboundLogFile));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                $"Failed to open log file.",
                LogMessageSeverity.Error,
                ex);
        }
    }

    [RelayCommand]
    public static void DeleteLogFile()
    {
        try
        {
            if (File.Exists(Variables.ReboundLogFile))
            {
                File.Delete(Variables.ReboundLogFile);
                ReboundLogger.WriteToLog(
                    "Rebound Service",
                    "Log file deleted");
            }
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                $"Failed to delete log file.",
                LogMessageSeverity.Error,
                ex);
        }
    }

    [RelayCommand]
    public async Task ToggleReboundAsync()
    {
        await _operationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            RunOnUiThread(() => IsLoading = true);

            if (IsReboundEnabled)
                await DisableReboundCoreAsync().ConfigureAwait(false);
            else
                await EnableReboundCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                $"ToggleReboundAsync failed.",
                LogMessageSeverity.Error,
                ex);
        }
        finally
        {
            RunOnUiThread(() => IsLoading = false);
            _operationLock.Release();
        }
    }

    [RelayCommand]
    public async Task EnableRebound()
    {
        await _operationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            RunOnUiThread(() => IsLoading = true);
            await EnableReboundCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "EnableRebound failed",
                LogMessageSeverity.Error,
                ex);
        }
        finally
        {
            RunOnUiThread(() => IsLoading = false);
            _operationLock.Release();
        }
    }

    private async Task EnableReboundCoreAsync()
    {
        ReboundLogger.WriteToLog(
            "Rebound Service",
            "Enabling Rebound");

        if (Catalog.MandatoryMods == null)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "ERROR: MandatoryMods is null");
            return;
        }

        foreach (var mod in Catalog.MandatoryMods)
        {
            try
            {
                await mod.InstallAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReboundLogger.WriteToLog(
                    "Rebound Service",
                    $"Failed to install mandatory mod {mod.Name}",
                    LogMessageSeverity.Error,
                    ex);
            }
        }

        var enabled = await LoadModsStatesCoreAsync(manageLoadingState: false).ConfigureAwait(false);

        if (enabled)
        {
            Directory.CreateDirectory(Variables.ReboundDataFolder);
            await File.WriteAllTextAsync(Variables.ReboundCurrentVersionFile, Variables.ReboundVersion).ConfigureAwait(false);
        }

        await CheckForUpdatesAsync().ConfigureAwait(false);

        ReboundLogger.WriteToLog(
            "Rebound Service",
            enabled ? "Rebound enabled" : "Rebound enable completed with incomplete mandatory mods");
    }

    private void Mod_OnConfirmationRequested(object? sender, ModConfirmationPromptEventArgs e)
    {
        var dispatcher = App.MainWindow?.DispatcherQueue;
        if (dispatcher is null)
        {
            e.CogArgs.UserResponse.TrySetResult(false);
            return;
        }

        var mod = sender as Mod;

        if (!dispatcher.TryEnqueue(() => _ = ShowConfirmationDialogAsync(mod, e)))
        {
            e.CogArgs.UserResponse.TrySetResult(false);
        }
    }

    private async Task ShowConfirmationDialogAsync(Mod? mod, ModConfirmationPromptEventArgs e)
    {
        await _dialogLock.WaitAsync().ConfigureAwait(true);
        try
        {
            var xamlRoot = App.MainWindow?.Content?.XamlRoot;
            if (xamlRoot is null)
            {
                e.CogArgs.UserResponse.TrySetResult(false);
                return;
            }

            string title;
            StackPanel contentPanel = new() { Spacing = 8 };
            string primaryButtonText;
            string closeButtonText;
            ContentDialogButton defaultButton;

            switch (e.CogTypeName)
            {
                case "ProcessLaunchCog":
                    {
                        title = LocalizedResource.GetLocalizedString("DialogProcessLauncherTitle");
                        contentPanel.Children.Add(new TextBlock
                        {
                            Text = LocalizedResource.GetLocalizedStringFromTemplate("DialogProcessLauncherText", mod?.Name ?? string.Empty),
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap
                        });
                        primaryButtonText = LocalizedResource.GetLocalizedString("ButtonAllow");
                        closeButtonText = LocalizedResource.GetLocalizedString("ButtonDoNotAllow");
                        defaultButton = ContentDialogButton.Primary;
                        break;
                    }
                case "ProcessKillCog":
                    {
                        title = LocalizedResource.GetLocalizedString("DialogProcessKillTitle");
                        contentPanel.Children.Add(new TextBlock
                        {
                            Text = LocalizedResource.GetLocalizedStringFromTemplate("DialogProcessKillText", mod?.Name ?? string.Empty),
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap
                        });
                        primaryButtonText = LocalizedResource.GetLocalizedString("ButtonAllow");
                        closeButtonText = LocalizedResource.GetLocalizedString("ButtonDoNotAllow");
                        defaultButton = ContentDialogButton.Primary;
                        break;
                    }
                case "PackageCog":
                    {
                        title = LocalizedResource.GetLocalizedString("DialogStorePackageTitle");
                        contentPanel.Children.Add(new TextBlock
                        {
                            Text = LocalizedResource.GetLocalizedStringFromTemplate("DialogStorePackageText", mod?.Name ?? string.Empty),
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap
                        });
                        var checkBox = new CheckBox
                        {
                            Content = LocalizedResource.GetLocalizedString("DialogDoNotAskAgain")
                        };
                        checkBox.Checked += (s, args) => SettingsManager.SetValue("DoNotAskAgain_PackageCog", "rebound", true);
                        checkBox.Unchecked += (s, args) => SettingsManager.SetValue("DoNotAskAgain_PackageCog", "rebound", false);
                        contentPanel.Children.Add(checkBox);
                        primaryButtonText = LocalizedResource.GetLocalizedString("ButtonRemove");
                        closeButtonText = LocalizedResource.GetLocalizedString("ButtonKeep");
                        defaultButton = ContentDialogButton.Primary;
                        break;
                    }
                default:
                    {
                        title = LocalizedResource.GetLocalizedString("DialogCogTitle");
                        contentPanel.Children.Add(new TextBlock
                        {
                            Text = LocalizedResource.GetLocalizedString("DialogCogText"),
                            TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap
                        });
                        primaryButtonText = LocalizedResource.GetLocalizedString("ButtonAllow");
                        closeButtonText = LocalizedResource.GetLocalizedString("ButtonDoNotAllow");
                        defaultButton = ContentDialogButton.Primary;
                        break;
                    }
            }

            var dialog = new ContentDialog()
            {
                Title = title,
                Content = contentPanel,
                PrimaryButtonText = primaryButtonText,
                CloseButtonText = closeButtonText,
                DefaultButton = defaultButton,
                XamlRoot = xamlRoot
            };

            var result = await dialog.ShowAsync();
            e.CogArgs.UserResponse.TrySetResult(result == ContentDialogResult.Primary);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "Failed to display confirmation dialog.",
                LogMessageSeverity.Error,
                ex);
            e.CogArgs.UserResponse.TrySetResult(false);
        }
        finally
        {
            _dialogLock.Release();
        }
    }

    [RelayCommand]
    public async Task DisableReboundAsync()
    {
        await _operationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            RunOnUiThread(() => IsLoading = true);
            await DisableReboundCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "Rebound Service",
                "DisableReboundAsync failed",
                LogMessageSeverity.Error,
                ex);
        }
        finally
        {
            RunOnUiThread(() => IsLoading = false);
            _operationLock.Release();
        }
    }

    private async Task DisableReboundCoreAsync()
    {
        ReboundLogger.WriteToLog(
            "Rebound Service",
            "Disabling Rebound");

        // Uninstall optional mods first before removing mandatory infrastructure mods
        if (Catalog.Mods != null)
        {
            foreach (var mod in Catalog.Mods)
            {
                if (!mod.IsInstalled && mod.IsIntact)
                    continue;

                try
                {
                    await mod.UninstallAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ReboundLogger.WriteToLog(
                        "Rebound Service",
                        $"Failed to uninstall mod {mod.Name}",
                        LogMessageSeverity.Error,
                        ex);
                }
            }
        }

        // Uninstall mandatory mods in reverse catalog order
        if (Catalog.MandatoryMods != null)
        {
            foreach (var mod in Catalog.MandatoryMods.Reverse())
            {
                if (!mod.IsInstalled && mod.IsIntact)
                    continue;

                try
                {
                    await mod.UninstallAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ReboundLogger.WriteToLog(
                        "Rebound Service",
                        $"Failed to uninstall mandatory mod {mod.Name}",
                        LogMessageSeverity.Error,
                        ex);
                }
            }
        }

        await LoadModsStatesCoreAsync(manageLoadingState: false).ConfigureAwait(false);
        await CheckForUpdatesAsync().ConfigureAwait(false);

        ReboundLogger.WriteToLog(
            "Rebound Service",
            "Rebound disabled");
    }
}