// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Rebound.ControlPanel.Services;
using Rebound.Core.Environment;
using Rebound.Core.Native.Wrappers;
using Rebound.Forge;
using Rebound.Forge.Cogs;
using Rebound.Forge.Engines;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Com;
using Windows.Win32.System.Services;
using Windows.Win32.System.TaskScheduler;

namespace Rebound.ControlPanel.ViewModels;

internal partial class PrivacyAndUserChoiceViewModel : ObservableObject
{
    private const string DisableSoftLandingKey = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent";
    private const string DisableSoftLandingValue = "DisableSoftLanding";
    private const string WindowsTipsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string WindowsTipsValue = "SoftLandingEnabled";
    private const string OnlineSpeechKey = @"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy";
    private const string OnlineSpeechValue = "HasAccepted";
    private const string PowerShellPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\PowerShell";
    private const string PowerShellEnableScriptsValue = "EnableScripts";

    [ObservableProperty] public partial bool IsElevated { get; set; }

    private bool _initializing = true;
    private HashSet<string> _presentDmaFlags = new(StringComparer.OrdinalIgnoreCase);

    public PrivacyAndUserChoiceViewModel()
    {
        IsElevated = ApplicationEnvironment.IsRunningAsAdmin();
    }

    public async Task LoadAsync()
    {
        bool isElevated = IsElevated;
        var snapshot = await Task.Run(() => ReadStateSnapshot(isElevated));

        _initializing = true;
        try
        {
            ApplySnapshot(snapshot);
        }
        finally
        {
            _initializing = false;
        }
    }

    private sealed class PrivacyStateSnapshot
    {
        public Dictionary<string, bool> DmaStates { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsUcpdEnabled { get; init; }
        public int WindowsUpdateState { get; init; }
        public bool AllowDriversInWindowsUpdate { get; init; }
        public bool GetUpdatesAsSoonAsPossible { get; init; }
        public bool RestartAsSoonAsPossible { get; init; }
        public bool AllowOtherUpdatesThroughWU { get; init; }
        public bool NotifyOnUpdate { get; init; }
        public bool HideSettingsPage { get; init; }
        public bool CopilotInNotepad { get; init; }
        public bool CopilotInSettings { get; init; }
        public bool CopilotInPaint { get; init; }
        public bool IsRecallOn { get; init; }
        public bool IsRecallSnapshotsOn { get; init; }
        public bool IsClickToDoOn { get; init; }
        public bool IsSmartScreenEnabled { get; init; }
        public int SudoLevel { get; init; }
        public int PowerShellLevel { get; init; }
        public bool IsScriptHostEnabled { get; init; }
        public bool IsMarkOfTheWebEnabled { get; init; }
        public bool DeveloperMode { get; init; }
        public int TelemetryLevel { get; init; }
        public bool IsTailoredExperiencesEnabled { get; init; }
        public bool IsAdvertisingIdEnabled { get; init; }
        public bool IsActivityHistoryEnabled { get; init; }
        public bool IsWindowsCeipEnabled { get; init; }
        public bool IsErrorReportingEnabled { get; init; }
        public bool IsOnlineSpeechRecognitionEnabled { get; init; }
        public bool IsLocationServicesEnabled { get; init; }
        public bool IsApplicationTelemetryEnabled { get; init; }
        public bool IsTypingAndInkingDataCollectionEnabled { get; init; }
        public bool IsTypingAndInkingPersonalizationEnabled { get; init; }
        public bool IsApplicationLaunchTrackingEnabled { get; init; }
        public bool IsSuggestedSettingsContentEnabled { get; init; }
        public bool IsSuggestedNotificationsEnabled { get; init; }
        public bool IsLockScreenTipsEnabled { get; init; }
        public bool IsWindowsTipsEnabled { get; init; }
        public bool IsWindowsWelcomeExperienceEnabled { get; init; }
        public bool IsFinishSettingUpDeviceEnabled { get; init; }
        public bool IsGetStartedEnabled { get; init; }
        public bool IsEdgeInstalled { get; init; }
        public bool IsOneDriveInstalled { get; init; }
    }

    private static PrivacyStateSnapshot ReadStateSnapshot(bool isElevated)
    {
        bool copilotInNotepad = false;
        try
        {
            var appData = Microsoft.Windows.Storage.ApplicationData
                .GetForPackageFamily("Microsoft.WindowsNotepad_8wekyb3d8bbwe");
            if (appData != null)
            {
                appData.LocalSettings.Values.TryGetValue("RewriteEnabled", out var value);
                copilotInNotepad = value is not bool v || v;
            }
        }
        catch { }

        bool isSuggestedSettingsContent =
            RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.SuggestedContentSettings, true)
            && RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.SuggestedContentSettings2, true)
            && RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.SuggestedContentSettings3, true);
        bool isSuggestedNotifications = RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.MicrosoftPromotionalNotifications, true);
        bool isLockScreenTips = RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.LockScreenTipsEnabled, true);
        bool isWindowsTips = RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, WindowsTipsKey, WindowsTipsValue, true);
        bool isWelcomeExperience = RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.WelcomeExperienceEnabled, true);
        bool isFinishSettingUp = RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.ScoobeSystemSettingEnabled, true);
        bool isOnlineSpeech = RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, OnlineSpeechKey, OnlineSpeechValue, true);
        bool isTailoredExperiences = RegistrySettingsEngine.GetValue<int>(RegistryHive.CurrentUser, RegistrySettingsCatalog.TailoredExperiences, 0) == 0;
        bool isAdvertisingId = RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.AdvertisingId, true);
        bool isMarkOfTheWeb = RegistrySettingsEngine.GetValue<int>(RegistryHive.CurrentUser, RegistrySettingsCatalog.SaveZoneInformation, 2) != 1;
        bool isTypingPersonalization =
            !RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.RestrictImplicitTextCollection, false)
            && !RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.RestrictImplicitInkCollection, false);
        bool isAppLaunchTracking = RegistrySettingsEngine.GetBool(RegistryHive.CurrentUser, RegistrySettingsCatalog.TrackApplicationLaunches, true);

        Dictionary<string, bool> dmaStates = new(StringComparer.OrdinalIgnoreCase);
        bool isUcpdEnabled = false;
        int windowsUpdateState = 0;
        bool allowDrivers = true;
        bool getUpdatesAsap = false;
        bool restartAsap = false;
        bool allowOtherUpdates = false;
        bool notifyOnUpdate = false;
        bool hideSettingsPage = false;
        bool copilotInSettings = true;
        bool copilotInPaint = true;
        bool isRecallOn = false;
        bool isRecallSnapshotsOn = false;
        bool isClickToDoOn = true;
        bool isSmartScreen = true;
        int sudoLevel = 0;
        int powerShellLevel = 0;
        bool isScriptHost = true;
        bool developerMode = false;
        int telemetryLevel = 2;
        bool isActivityHistory = true;
        bool isCeip = true;
        bool isErrorReporting = true;
        bool isLocation = true;
        bool isAppTelemetry = true;
        bool isTypingCollection = true;
        bool isGetStarted = true;

        if (isElevated)
        {
            dmaStates = DMAService.ReadAllDmaFeatureStates();
            isUcpdEnabled = GetIsUcpdEnabled();

            bool noUI = RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.SetDisableUXWUAccess);
            if (noUI)
            {
                windowsUpdateState = 3;
            }
            else if (RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.NoAutoUpdate))
            {
                windowsUpdateState = 2;
            }
            else
            {
                int auOptions = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.AUOptions);
                windowsUpdateState = auOptions switch
                {
                    2 => 1,
                    4 => 0,
                    _ => 0
                };
            }

            allowDrivers = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.ExcludeWUDriversInQualityUpdate) == 0;
            getUpdatesAsap = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.IsContinuousInnovationOptedIn) == 1;
            restartAsap = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.IsExpedited) == 1;
            allowOtherUpdates = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.AllowMUUpdateService) == 1;
            notifyOnUpdate = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.RestartNotificationsAllowed2) == 1;

            string? settingsPageVisibility = RegistrySettingsEngine.GetValue<string>(RegistryHive.LocalMachine, RegistrySettingsCatalog.SettingsPageVisibility);
            hideSettingsPage = IsWindowsUpdateHidden(settingsPageVisibility);

            copilotInSettings = !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.DisableSettingsAgent);
            copilotInPaint =
                !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.DisableCocreator) &&
                !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.DisableGenerativeFill) &&
                !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.DisableImageCreator);
            isRecallOn = RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.AllowRecallEnablement);
            isRecallSnapshotsOn = isRecallOn && !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.DisableAIDataAnalysis);
            isClickToDoOn = !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.DisableClickToDo);

            isSmartScreen = RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.EnableSmartScreen, true);

            int sudoValue = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.EnableSudo);
            sudoLevel = sudoValue switch
            {
                0 => 0,
                3 => 1,
                1 => 2,
                2 => 3,
                _ => 0
            };

            int enableScripts = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, PowerShellPolicyKey, PowerShellEnableScriptsValue, -1);
            string? powerShellValue = RegistrySettingsEngine.GetValue<string>(RegistryHive.LocalMachine, RegistrySettingsCatalog.PowerShellExecutionPolicy, null);
            powerShellLevel = enableScripts == 0
                ? 0
                : powerShellValue switch
                {
                    "Restricted" => 0,
                    "AllSigned" => 1,
                    "RemoteSigned" => 2,
                    "Unrestricted" => 3,
                    "Bypass" => 4,
                    _ => 0
                };

            isScriptHost = RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.WindowsScriptHostEnabled, true);

            developerMode =
                RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.AllowDevelopmentWithoutDevLicense) &&
                RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.AllowAllTrustedApps);

            telemetryLevel = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.AllowTelemetry, 3) switch
            {
                0 => 0,
                1 => 1,
                3 => 2,
                _ => 1
            };
            isActivityHistory = RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.PublishUserActivities, true);
            isCeip = RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.WindowsCeipEnabled, true);
            isErrorReporting = !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.WindowsErrorReportingDisabled, false);
            isLocation = RegistrySettingsEngine.GetValue<int>(RegistryHive.LocalMachine, RegistrySettingsCatalog.LocationServicesDisabled, 0) == 0;
            isAppTelemetry = RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.ApplicationTelemetryDisabled, true);
            isTypingCollection = RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, RegistrySettingsCatalog.AllowLinguisticDataCollection, true);
            isGetStarted = !RegistrySettingsEngine.GetBool(RegistryHive.LocalMachine, DisableSoftLandingKey, DisableSoftLandingValue, false);
        }

        return new PrivacyStateSnapshot
        {
            DmaStates = dmaStates,
            IsUcpdEnabled = isUcpdEnabled,
            WindowsUpdateState = windowsUpdateState,
            AllowDriversInWindowsUpdate = allowDrivers,
            GetUpdatesAsSoonAsPossible = getUpdatesAsap,
            RestartAsSoonAsPossible = restartAsap,
            AllowOtherUpdatesThroughWU = allowOtherUpdates,
            NotifyOnUpdate = notifyOnUpdate,
            HideSettingsPage = hideSettingsPage,
            CopilotInNotepad = copilotInNotepad,
            CopilotInSettings = copilotInSettings,
            CopilotInPaint = copilotInPaint,
            IsRecallOn = isRecallOn,
            IsRecallSnapshotsOn = isRecallSnapshotsOn,
            IsClickToDoOn = isClickToDoOn,
            IsSmartScreenEnabled = isSmartScreen,
            SudoLevel = sudoLevel,
            PowerShellLevel = powerShellLevel,
            IsScriptHostEnabled = isScriptHost,
            IsMarkOfTheWebEnabled = isMarkOfTheWeb,
            DeveloperMode = developerMode,
            TelemetryLevel = telemetryLevel,
            IsTailoredExperiencesEnabled = isTailoredExperiences,
            IsAdvertisingIdEnabled = isAdvertisingId,
            IsActivityHistoryEnabled = isActivityHistory,
            IsWindowsCeipEnabled = isCeip,
            IsErrorReportingEnabled = isErrorReporting,
            IsOnlineSpeechRecognitionEnabled = isOnlineSpeech,
            IsLocationServicesEnabled = isLocation,
            IsApplicationTelemetryEnabled = isAppTelemetry,
            IsTypingAndInkingDataCollectionEnabled = isTypingCollection,
            IsTypingAndInkingPersonalizationEnabled = isTypingPersonalization,
            IsApplicationLaunchTrackingEnabled = isAppLaunchTracking,
            IsSuggestedSettingsContentEnabled = isSuggestedSettingsContent,
            IsSuggestedNotificationsEnabled = isSuggestedNotifications,
            IsLockScreenTipsEnabled = isLockScreenTips,
            IsWindowsTipsEnabled = isWindowsTips,
            IsWindowsWelcomeExperienceEnabled = isWelcomeExperience,
            IsFinishSettingUpDeviceEnabled = isFinishSettingUp,
            IsGetStartedEnabled = isGetStarted,
            IsEdgeInstalled = FindEdgeSetup() is not null,
            IsOneDriveInstalled = CheckIsOneDriveInstalled(),
        };
    }

    private void ApplySnapshot(PrivacyStateSnapshot s)
    {
        ApplyDmaStates(s.DmaStates);
        IsUcpdEnabled = s.IsUcpdEnabled;
        WindowsUpdateState = s.WindowsUpdateState;
        AllowDriversInWindowsUpdate = s.AllowDriversInWindowsUpdate;
        GetUpdatesAsSoonAsPossible = s.GetUpdatesAsSoonAsPossible;
        RestartAsSoonAsPossible = s.RestartAsSoonAsPossible;
        AllowOtherUpdatesThroughWU = s.AllowOtherUpdatesThroughWU;
        NotifyOnUpdate = s.NotifyOnUpdate;
        HideSettingsPage = s.HideSettingsPage;
        CopilotInNotepad = s.CopilotInNotepad;
        CopilotInSettings = s.CopilotInSettings;
        CopilotInPaint = s.CopilotInPaint;
        IsRecallOn = s.IsRecallOn;
        IsRecallSnapshotsOn = s.IsRecallSnapshotsOn;
        IsClickToDoOn = s.IsClickToDoOn;
        IsSmartScreenEnabled = s.IsSmartScreenEnabled;
        SudoLevel = s.SudoLevel;
        PowerShellLevel = s.PowerShellLevel;
        IsScriptHostEnabled = s.IsScriptHostEnabled;
        IsMarkOfTheWebEnabled = s.IsMarkOfTheWebEnabled;
        DeveloperMode = s.DeveloperMode;
        TelemetryLevel = s.TelemetryLevel;
        IsTailoredExperiencesEnabled = s.IsTailoredExperiencesEnabled;
        IsAdvertisingIdEnabled = s.IsAdvertisingIdEnabled;
        IsActivityHistoryEnabled = s.IsActivityHistoryEnabled;
        IsWindowsCeipEnabled = s.IsWindowsCeipEnabled;
        IsErrorReportingEnabled = s.IsErrorReportingEnabled;
        IsOnlineSpeechRecognitionEnabled = s.IsOnlineSpeechRecognitionEnabled;
        IsLocationServicesEnabled = s.IsLocationServicesEnabled;
        IsApplicationTelemetryEnabled = s.IsApplicationTelemetryEnabled;
        IsTypingAndInkingDataCollectionEnabled = s.IsTypingAndInkingDataCollectionEnabled;
        IsTypingAndInkingPersonalizationEnabled = s.IsTypingAndInkingPersonalizationEnabled;
        IsApplicationLaunchTrackingEnabled = s.IsApplicationLaunchTrackingEnabled;
        IsSuggestedSettingsContentEnabled = s.IsSuggestedSettingsContentEnabled;
        IsSuggestedNotificationsEnabled = s.IsSuggestedNotificationsEnabled;
        IsLockScreenTipsEnabled = s.IsLockScreenTipsEnabled;
        IsWindowsTipsEnabled = s.IsWindowsTipsEnabled;
        IsWindowsWelcomeExperienceEnabled = s.IsWindowsWelcomeExperienceEnabled;
        IsFinishSettingUpDeviceEnabled = s.IsFinishSettingUpDeviceEnabled;
        IsGetStartedEnabled = s.IsGetStartedEnabled;
        IsEdgeInstalled = s.IsEdgeInstalled;
        IsOneDriveInstalled = s.IsOneDriveInstalled;
    }

    #region OneDrive

    [ObservableProperty] public partial bool IsOneDriveInstalled { get; set; }

    /// <summary>
    /// Kills OneDrive, runs the official hidden uninstaller, and wipes remaining folders.
    /// </summary>
    [RelayCommand]
    public async Task UninstallOneDriveAsync()
    {
        foreach (var process in Process.GetProcessesByName("OneDrive"))
        {
            using (process)
            {
                try { process.Kill(); } catch (System.ComponentModel.Win32Exception) { }
            }
        }

        string sysWow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        string uninstallerPath = Path.Combine(sysWow64, "OneDriveSetup.exe");

        if (!File.Exists(uninstallerPath))
        {
            string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            uninstallerPath = Path.Combine(system32, "OneDriveSetup.exe");
        }

        if (File.Exists(uninstallerPath))
        {
            var processInfo = new ProcessStartInfo
            {
                FileName = uninstallerPath,
                Arguments = "/uninstall",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(processInfo);
            if (process != null)
            {
                await process.WaitForExitAsync();
            }
        }
        IsOneDriveInstalled = CheckIsOneDriveInstalled();
    }

    /// <summary>
    /// Checks if OneDrive is installed by looking for the executable 
    /// in both per-user and per-machine installation directories.
    /// </summary>
    /// <returns>True if OneDrive is found, otherwise false.</returns>
    public static bool CheckIsOneDriveInstalled()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userPath = Path.Combine(localAppData, "Microsoft", "OneDrive", "OneDrive.exe");

        if (File.Exists(userPath))
            return true;

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string machinePath = Path.Combine(programFiles, "Microsoft OneDrive", "OneDrive.exe");

        if (File.Exists(machinePath))
            return true;

        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string machinePathX86 = Path.Combine(programFilesX86, "Microsoft OneDrive", "OneDrive.exe");

        if (File.Exists(machinePathX86))
            return true;

        return false;
    }

    #endregion

    #region Edge

    [ObservableProperty]
    public partial bool IsEdgeInstalled { get; set; }

    private static readonly string _edgeRoot =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft",
            "Edge",
            "Application");

    private void RefreshEdgeProperties()
    {
        IsEdgeInstalled = FindEdgeSetup() is not null;
    }

    [RelayCommand]
    public void UninstallEdge()
    {
        var setupPath = FindEdgeSetup();

        if (setupPath is null)
        {
            IsEdgeInstalled = false;
            return;
        }

        try
        {
            var command = $"& '{setupPath.Replace("'", "''", StringComparison.InvariantCultureIgnoreCase)}' " + "--uninstall --force-uninstall --system-level";
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                ArgumentList =
                {
                    "-NoProfile",
                    "-WindowStyle", "Hidden",
                    "-Command",
                    command
                },
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // UAC cancelled
        }
    }

    private static string? FindEdgeSetup()
    {
        if (!Directory.Exists(_edgeRoot))
            return null;

        var setup = Directory.EnumerateDirectories(_edgeRoot)
            .Select(path => new
            {
                Path = path,
                Version = Version.TryParse(
                    Path.GetFileName(path),
                    out var version)
                    ? version
                    : null
            })
            .Where(x => x.Version is not null)
            .OrderByDescending(x => x.Version)
            .Select(x => Path.Combine(x.Path, "Installer", "setup.exe"))
            .FirstOrDefault(File.Exists);

        return setup;
    }

    #endregion

    #region App packages

    public Mod Xbox = new()
    {
        Name = "Xbox",
        Id = new Guid("71C4A9E6-2F53-48BD-9061-D7E835A24CF9"),
        Variants =
        [
            new ModVariant
            {
                Name = "Xbox",
                Id = new Guid("C8521D74-9E36-4AB0-BF17-63A8D5E294FC"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Xbox",
                        CogId = new Guid("F36B7C15-A924-4D68-8E51-C2709AF43DB6"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9MV0B5HZVK9Z",
                            PackageFamilyName: "Microsoft.GamingApp_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Weather = new()
    {
        Name = "Weather",
        Id = new Guid("2A7F5C91-E384-4B62-9D17-6F0A82C5E4B3"),
        Variants =
        [
            new ModVariant
            {
                Name = "Weather",
                Id = new Guid("B63D8E24-7A51-4C90-AF36-19E5D2748BC1"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Weather",
                        CogId = new Guid("E914C672-35A8-4F21-BD69-7C53A0E846D2"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFJ3Q2",
                            PackageFamilyName: "Microsoft.BingWeather_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod ToDo = new()
    {
        Name = "To Do",
        Id = new Guid("F6A28D91-4C73-45E8-B2A6-917D53C04F8B"),
        Variants =
        [
            new ModVariant
            {
                Name = "To Do",
                Id = new Guid("A31E6C57-9B42-4D85-8F13-C67294E5B0AD"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "To Do",
                        CogId = new Guid("D84B215E-7639-4FA2-A8C1-5E97B3D6402F"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9NBLGGH5R558",
                            PackageFamilyName: "Microsoft.Todos_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod SoundRecorder = new()
    {
        Name = "Sound Recorder",
        Id = new Guid("3F8A6C21-94D7-4E52-B083-71C5A9F642DE"),
        Variants =
        [
            new ModVariant
            {
                Name = "Sound Recorder",
                Id = new Guid("A27E51D9-6B43-48F0-9C75-2D8A6314BEF9"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Sound Recorder",
                        CogId = new Guid("E64B92F7-15C8-4A36-A0D9-83F7C2516E4B"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFHWKN",
                            PackageFamilyName: "Microsoft.WindowsSoundRecorder_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Photos = new()
    {
        Name = "Photos",
        Id = new Guid("6F3B2A91-8D47-4C65-AE13-7590D2B846FC"),
        Variants =
        [
            new ModVariant
            {
                Name = "Photos",
                Id = new Guid("B8246D57-31FA-4E92-9C08-A7E5136BD2C4"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Photos",
                        CogId = new Guid("D19C73A4-56E8-4B21-AB95-638F0E274C1D"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFJBH4",
                            PackageFamilyName: "Microsoft.Windows.Photos_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod News = new()
    {
        Name = "News",
        Id = new Guid("B7E4C91A-5D62-4F38-A807-2C96E13B75D4"),
        Variants =
        [
            new ModVariant
            {
                Name = "News",
                Id = new Guid("D35A8F62-1C74-4B09-9E53-A6D287F41CB8"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "News",
                        CogId = new Guid("F81C3E57-6A29-45D0-B914-7E52C8A63B40"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFHVFW",
                            PackageFamilyName: "Microsoft.BingNews_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod MicrosoftSolitaireCollection = new()
    {
        Name = "Microsoft Solitaire Collection",
        Id = new Guid("4D8A2F71-C593-46E8-B0A4-917C65D3F829"),
        Variants =
        [
            new ModVariant
            {
                Name = "Microsoft Solitaire Collection",
                Id = new Guid("A7E34C19-6285-4F0B-95D2-C8617B4E3A50"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Microsoft Solitaire Collection",
                        CogId = new Guid("E52B96D4-7138-4AC0-BF57-29C8E641A3D7"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFHWD2",
                            PackageFamilyName: "Microsoft.MicrosoftSolitaireCollection_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Microsoft365Copilot = new()
    {
        Name = "Microsoft 365 Copilot (Office web app)",
        Id = new Guid("71D4C8A2-5F39-46BE-9A17-C063E84B25D1"),
        Variants =
        [
            new ModVariant
            {
                Name = "Microsoft 365 Copilot (Office web app)",
                Id = new Guid("E6A13F79-2C54-4D08-BB62-95F7A3C841DE"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Microsoft 365 Copilot (Office web app)",
                        CogId = new Guid("4B9E27D6-83F1-45AC-A750-C12D68E39F54"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRD29V9",
                            PackageFamilyName: "Microsoft.MicrosoftOfficeHub_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod MediaPlayer = new()
    {
        Name = "Media Player",
        Id = new Guid("B6F21A93-5D47-4C80-AE16-739C28F54D02"),
        Variants =
        [
            new ModVariant
            {
                Name = "Media Player",
                Id = new Guid("E84C7B25-91D3-46FA-B802-5A67CE1394F8"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Media Player",
                        CogId = new Guid("3A9E56D1-C742-4F08-BB35-8162D7E94AC6"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFJ3PT",
                            PackageFamilyName: "Microsoft.ZuneMusic_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Copilot = new()
    {
        Name = "Copilot",
        Id = new Guid("6B3E9F41-8D27-4A65-B0C4-51F72E9D83A6"),
        Variants =
        [
            new ModVariant
            {
                Name = "Copilot",
                Id = new Guid("E14A72C9-5F63-4B08-9D31-76C8E5A204BF"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Copilot",
                        CogId = new Guid("A83D51F7-2C94-46E0-B718-5E9C3A62D4F1"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9NHT9RB2F4HD",
                            PackageFamilyName: "Microsoft.Copilot_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Clock = new()
    {
        Name = "Clock",
        Id = new Guid("5F8A1C72-3D64-4E91-B8F2-6A0C9D47E153"),
        Variants =
        [
            new ModVariant
            {
                Name = "Clock",
                Id = new Guid("A42E7B19-8C35-46D0-9F61-2B7E5A83C4D6"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Clock",
                        CogId = new Guid("D91C4E58-72A6-4F03-BD89-1C5E7A26F4B0"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFJ3PR",
                            PackageFamilyName: "Microsoft.WindowsAlarms_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Clipchamp = new()
    {
        Name = "Clipchamp",
        Id = new Guid("F2C84A61-7D35-4E92-B806-1A5F39C7E4D2"),
        Variants =
        [
            new ModVariant
            {
                Name = "Clipchamp",
                Id = new Guid("9B17E5C3-42A8-4F76-AC91-D63E28B507EF"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Clipchamp",
                        CogId = new Guid("C63A9F28-15D4-47B0-8E72-F5A1C904B6D3"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9P1J8S7CCWWT",
                            PackageFamilyName: "Clipchamp.Clipchamp_yxz26nhyzhsrt")
                    }
                ]
            }
        ]
    };

    public Mod Camera = new()
    {
        Name = "Camera",
        Id = new Guid("7D42B8E1-5C96-4A37-9F20-63E8D154AB72"),
        Variants =
        [
            new ModVariant
            {
                Name = "Camera",
                Id = new Guid("C5A91743-E268-4B90-A6D1-82F35CE7490B"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Camera",
                        CogId = new Guid("E1846F92-7A53-4C2D-B905-D7A61E38F4CB"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFJBBG",
                            PackageFamilyName: "Microsoft.WindowsCamera_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Calculator = new()
    {
        Name = "Calculator",
        Id = new Guid("8F3C1D72-A649-4B5E-92D8-C607E4A13F85"),
        Variants =
        [
            new ModVariant
            {
                Name = "Calculator",
                Id = new Guid("D41A7E96-2C53-48B9-AF17-6E82C5D30471"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Calculator",
                        CogId = new Guid("5B9E2A43-7D16-4FC8-B851-C394E6072A9D"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFHVN5",
                            PackageFamilyName: "Microsoft.WindowsCalculator_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Bing = new()
    {
        Name = "Bing",
        Id = new Guid("5A8D31E7-42C6-4F95-B1D8-73E9A26C540B"),
        Variants =
        [
            new ModVariant
            {
                Name = "Bing",
                Id = new Guid("C61F8A24-9D53-47B0-AE72-35D4C9186F0A"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Bing",
                        CogId = new Guid("E93B57C1-6A48-4D82-9F15-C27E4A6B830D"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9NZBF4GT040C",
                            PackageFamilyName: "Microsoft.BingSearch_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod XboxGameBar = new()
    {
        Name = "Xbox Game Bar",
        Id = new Guid("B7E42C91-6D35-4A8F-93C7-1E5F20D84AB6"),
        Variants =
        [
            new ModVariant
            {
                Name = "Xbox Game Bar",
                Id = new Guid("4C8A17E3-92F6-45B1-A7D9-63E0C52F8B14"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Xbox Game Bar",
                        CogId = new Guid("E6D351A9-7C24-48F0-B583-2A9E74C16D5B"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9NZKPSTSNW4P",
                            PackageFamilyName: "Microsoft.XboxGamingOverlay_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod WindowsWebExperiencePack = new()
    {
        Name = "Windows Web Experience Pack",
        Id = new Guid("D3A7F6C1-5E92-4B84-AF31-9C7D2E6085B4"),
        Variants =
        [
            new ModVariant
            {
                Name = "Windows Web Experience Pack",
                Id = new Guid("72E4B9A6-C813-4F57-8D20-B6A31E95C742"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Windows Web Experience Pack",
                        CogId = new Guid("A5C28E71-3D96-46B0-91F4-E7A52C638D09"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9MSSGKG348SP",
                            PackageFamilyName: "MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy")
                    }
                ]
            }
        ]
    };

    public Mod Terminal = new()
    {
        Name = "Terminal",
        Id = new Guid("6F1E9C43-2A7D-4B85-9D16-C0E54F73A8B2"),
        Variants =
        [
            new ModVariant
            {
                Name = "Terminal",
                Id = new Guid("B8C2D741-5E39-46AF-91D2-73C8E4A6F05B"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Terminal",
                        CogId = new Guid("E4A97C12-8F56-4D3B-B0E7-2C61A9F5843D"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9N0DX20HK701",
                            PackageFamilyName: "Microsoft.WindowsTerminal_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod SnippingTool = new()
    {
        Name = "Snipping Tool",
        Id = new Guid("5C8E2A71-4D93-46B0-AF15-7E36C9D842B5"),
        Variants =
        [
            new ModVariant
            {
                Name = "Snipping Tool",
                Id = new Guid("A63F1C98-7254-4E0B-BD37-91C5E8A462F0"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Snipping Tool",
                        CogId = new Guid("D17B5E43-8C26-49F1-A072-63E94C815BD7"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9MZ95KL8MR0L",
                            PackageFamilyName: "Microsoft.ScreenSketch_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod PhoneLink = new()
    {
        Name = "Phone Link",
        Id = new Guid("3A7E91C4-5D28-46B0-8F13-C692E74A5B36"),
        Variants =
        [
            new ModVariant
            {
                Name = "Phone Link",
                Id = new Guid("E14C6B82-9375-4A0D-BF61-28D5E9037C4A"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Phone Link",
                        CogId = new Guid("72F5A1D9-4C63-48BE-A807-E9316D2F5B4C"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9NMPJ99VJBWV",
                            PackageFamilyName: "Microsoft.YourPhone_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod People = new()
    {
        Name = "People",
        Id = new Guid("7A4D2E91-6F83-4B5C-A017-C9E6D34872FA"),
        Variants =
        [
            new ModVariant
            {
                Name = "People",
                Id = new Guid("B6C1F509-38D7-4E2A-9A64-F175C8230E4B"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "People",
                        CogId = new Guid("E29A7C46-51B8-4D03-BF95-63C2E8174A0D"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9NBLGGH10PG8",
                            PackageFamilyName: "Microsoft.People_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Paint = new()
    {
        Name = "Paint",
        Id = new Guid("6D8F2A41-C573-4B96-AE10-7C4D91F83562"),
        Variants =
        [
            new ModVariant
            {
                Name = "Paint",
                Id = new Guid("A14E6C83-29B7-45D0-9F52-E8C31A76B904"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Paint",
                        CogId = new Guid("F53B918D-64E2-4A07-B6C9-21D8753F0AE4"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9PCFS5B6T72H",
                            PackageFamilyName: "Microsoft.Paint_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod Notepad = new()
    {
        Name = "Notepad",
        Id = new Guid("4F7A1C92-6B35-4E08-AFD3-91C2B7D5E640"),
        Variants =
        [
            new ModVariant
            {
                Name = "Notepad",
                Id = new Guid("B83E5D14-29F6-47C1-9A70-E6D4B2F8135C"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Notepad",
                        CogId = new Guid("D26A8F73-51C4-4B09-BE62-7C935E1A4F80"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9MSMLRH6LZF3",
                            PackageFamilyName: "Microsoft.WindowsNotepad_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod MicrosoftStore = new()
    {
        Name = "Microsoft Store",
        Id = new Guid("5D2A8F41-C693-47BE-A105-72F9D638E2C4"),
        Variants =
        [
            new ModVariant
            {
                Name = "Microsoft Store",
                Id = new Guid("E741C529-8B36-4DA0-9F52-61A7D3C845BE"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Microsoft Store",
                        CogId = new Guid("B936E174-5C82-4AF9-AE31-7D628F450CB9"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9WZDNCRFJBMP",
                            PackageFamilyName: "Microsoft.WindowsStore_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod GetHelp = new()
    {
        Name = "Get Help",
        Id = new Guid("3F7A2C91-6E54-4D83-B9A7-1C2E8F5064D3"),
        Variants =
        [
            new ModVariant
            {
                Name = "Get Help",
                Id = new Guid("A85D4E27-91C6-47B2-8F3A-D60E5C7194AB"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Get Help",
                        CogId = new Guid("D2947B63-5A18-4CE9-AF72-83E1C6059B4D"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9PKDZBMV1H3T",
                            PackageFamilyName: "Microsoft.GetHelp_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    public Mod FeedbackHub = new()
    {
        Name = "Feedback Hub",
        Id = new Guid("9EFB1576-6460-4081-8DFC-96303E8FBD49"),
        Variants =
        [
            new ModVariant
            {
                Name = "Feedback Hub",
                Id = new Guid("C7D55740-1162-47D3-89C6-E9BC21DE8843"),
                Cogs =
                [
                    new PackageCog
                    {
                        CogName = "Feedback Hub",
                        CogId = new Guid("C84B5E29-87E4-4839-AE5E-1D7A692D3D9A"),
                        DoPackageManagementOn = PackageManagementTriggeredOn.Both,
                        Target = new PackageTarget(
                            PackageTargetType.Store,
                            StoreProductId: "9NBLGGH4R32N",
                            PackageFamilyName: "Microsoft.WindowsFeedbackHub_8wekyb3d8bbwe")
                    }
                ]
            }
        ]
    };

    #endregion

    #region Get Started

    [ObservableProperty] public partial bool IsGetStartedEnabled { get; set; }

    partial void OnIsGetStartedEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            DisableSoftLandingKey,
            DisableSoftLandingValue,
            !value);
    }

    #endregion

    #region Content

    [ObservableProperty]
    public partial bool IsSuggestedSettingsContentEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsSuggestedNotificationsEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsLockScreenTipsEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsWindowsTipsEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsWindowsWelcomeExperienceEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsFinishSettingUpDeviceEnabled { get; set; }

    partial void OnIsSuggestedSettingsContentEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.SuggestedContentSettings,
            value);

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.SuggestedContentSettings2,
            value);

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.SuggestedContentSettings3,
            value);
    }

    partial void OnIsSuggestedNotificationsEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.MicrosoftPromotionalNotifications,
            value);
    }

    partial void OnIsLockScreenTipsEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.LockScreenTipsEnabled,
            value);
    }

    partial void OnIsWindowsTipsEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            WindowsTipsKey,
            WindowsTipsValue,
            value);
    }

    partial void OnIsWindowsWelcomeExperienceEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.WelcomeExperienceEnabled,
            value);
    }

    partial void OnIsFinishSettingUpDeviceEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.ScoobeSystemSettingEnabled,
            value);
    }

    #endregion

    #region PrivacyLow

    [ObservableProperty]
    public partial bool IsApplicationTelemetryEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsTypingAndInkingDataCollectionEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsTypingAndInkingPersonalizationEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsApplicationLaunchTrackingEnabled { get; set; }

    partial void OnIsApplicationTelemetryEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.ApplicationTelemetryDisabled,
            value);
    }

    partial void OnIsTypingAndInkingDataCollectionEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.AllowLinguisticDataCollection,
            value);
    }

    partial void OnIsTypingAndInkingPersonalizationEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.RestrictImplicitTextCollection,
            !value);

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.RestrictImplicitInkCollection,
            !value);
    }

    partial void OnIsApplicationLaunchTrackingEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.TrackApplicationLaunches,
            value);
    }

    #endregion

    #region PrivacyMedium

    [ObservableProperty]
    public partial bool IsWindowsCeipEnabled { get; set; }

    partial void OnIsWindowsCeipEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.WindowsCeipEnabled,
            value);
    }

    [ObservableProperty]
    public partial bool IsErrorReportingEnabled { get; set; }

    partial void OnIsErrorReportingEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.WindowsErrorReportingDisabled,
            !value);
    }

    [ObservableProperty]
    public partial bool IsOnlineSpeechRecognitionEnabled { get; set; }

    partial void OnIsOnlineSpeechRecognitionEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            OnlineSpeechKey,
            OnlineSpeechValue,
            value);
    }

    [ObservableProperty]
    public partial bool IsLocationServicesEnabled { get; set; }

    partial void OnIsLocationServicesEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.LocationServicesDisabled,
            value ? 0 : 1);
    }

    #endregion

    #region PrivacyHigh

    [ObservableProperty] public partial int TelemetryLevel { get; set; }

    [ObservableProperty] public partial bool IsTailoredExperiencesEnabled { get; set; }

    [ObservableProperty] public partial bool IsAdvertisingIdEnabled { get; set; }

    [ObservableProperty] public partial bool IsActivityHistoryEnabled { get; set; }

    partial void OnTelemetryLevelChanged(int value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.AllowTelemetry,
            value switch
            {
                0 => 0,
                1 => 1,
                2 => 3,
                _ => 1
            });
    }

    partial void OnIsTailoredExperiencesEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.TailoredExperiences,
            value ? 0 : 1);
    }

    partial void OnIsAdvertisingIdEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.AdvertisingId,
            value);
    }

    partial void OnIsActivityHistoryEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.PublishUserActivities,
            value);
    }

    #endregion

    #region Developer mode

    [ObservableProperty] public partial bool DeveloperMode { get; set; }

    partial void OnDeveloperModeChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.AllowDevelopmentWithoutDevLicense,
            value);

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.AllowAllTrustedApps,
            value);
    }

    #endregion

    #region Execution policies

    [ObservableProperty] public partial int PowerShellLevel { get; set; }

    [ObservableProperty] public partial bool IsScriptHostEnabled { get; set; }

    [ObservableProperty] public partial bool IsMarkOfTheWebEnabled { get; set; }

    partial void OnPowerShellLevelChanged(int value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            PowerShellPolicyKey,
            PowerShellEnableScriptsValue,
            1);

        RegistrySettingsEngine.SetString(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.PowerShellExecutionPolicy,
            value switch
            {
                0 => "Restricted",
                1 => "AllSigned",
                2 => "RemoteSigned",
                3 => "Unrestricted",
                4 => "Bypass",
                _ => "Restricted"
            });
    }

    partial void OnIsScriptHostEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.WindowsScriptHostEnabled,
            value);
    }

    partial void OnIsMarkOfTheWebEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.CurrentUser,
            RegistrySettingsCatalog.SaveZoneInformation,
            value ? 2 : 1);
    }

    #endregion

    #region Sudo

    [ObservableProperty] public partial int SudoLevel { get; set; }

    partial void OnSudoLevelChanged(int value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.EnableSudo,
            value switch
            {
                0 => 0,
                1 => 3,
                2 => 1,
                3 => 2,
                _ => 0
            });
    }

    #endregion

    #region "Smart"Screen

    [ObservableProperty] public partial bool IsSmartScreenEnabled { get; set; }

    partial void OnIsSmartScreenEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.EnableSmartScreen,
            value);
    }

    #endregion

    #region Copilot

    [ObservableProperty] public partial bool CopilotInSettings { get; set; }

    [ObservableProperty] public partial bool CopilotInPaint { get; set; }

    [ObservableProperty] public partial bool CopilotInNotepad { get; set; }

    [ObservableProperty] public partial bool IsRecallOn { get; set; }

    [ObservableProperty] public partial bool IsRecallSnapshotsOn { get; set; }

    [ObservableProperty] public partial bool IsClickToDoOn { get; set; }

    partial void OnCopilotInSettingsChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.DisableSettingsAgent,
            !value);
    }

    partial void OnCopilotInPaintChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.DisableCocreator,
            !value);

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.DisableGenerativeFill,
            !value);

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.DisableImageCreator,
            !value);
    }

    partial void OnCopilotInNotepadChanged(bool value)
    {
        if (_initializing)
            return;

        try
        {
            var appData = Microsoft.Windows.Storage.ApplicationData
                .GetForPackageFamily("Microsoft.WindowsNotepad_8wekyb3d8bbwe");
            if (appData != null)
                appData.LocalSettings.Values["RewriteEnabled"] = value;
        }
        catch { }
    }

    partial void OnIsRecallOnChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.AllowRecallEnablement,
            value);

        if (!value)
        {
            IsRecallSnapshotsOn = false;
        }
    }

    partial void OnIsRecallSnapshotsOnChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.DisableAIDataAnalysis,
            !value);
    }

    partial void OnIsClickToDoOnChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetBool(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.DisableClickToDo,
            !value);
    }

    #endregion

    #region Windows Update

    [ObservableProperty] public partial int WindowsUpdateState { get; set; }

    [ObservableProperty] public partial bool AllowDriversInWindowsUpdate { get; set; }

    [ObservableProperty] public partial bool GetUpdatesAsSoonAsPossible { get; set; }

    [ObservableProperty] public partial bool RestartAsSoonAsPossible { get; set; }

    [ObservableProperty] public partial bool AllowOtherUpdatesThroughWU { get; set; }

    [ObservableProperty] public partial bool NotifyOnUpdate { get; set; }

    [ObservableProperty] public partial bool HideSettingsPage { get; set; }

    partial void OnWindowsUpdateStateChanged(int value)
    {
        if (_initializing)
            return;

        switch (value)
        {
            case 0: // Automatic
                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.NoAutoUpdate,
                    0);

                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.AUOptions,
                    4);

                RegistrySettingsEngine.DeleteValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.SetDisableUXWUAccess);

                HideSettingsPage = false;
                break;

            case 1: // Ask for consent
                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.NoAutoUpdate,
                    0);

                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.AUOptions,
                    2);

                RegistrySettingsEngine.DeleteValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.SetDisableUXWUAccess);

                HideSettingsPage = false;
                break;

            case 2: // Manual
                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.NoAutoUpdate,
                    1);

                RegistrySettingsEngine.DeleteValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.AUOptions);

                RegistrySettingsEngine.DeleteValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.SetDisableUXWUAccess);

                HideSettingsPage = false;
                break;

            case 3: // Disabled
                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.NoAutoUpdate,
                    1);

                RegistrySettingsEngine.DeleteValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.AUOptions);

                RegistrySettingsEngine.SetBool(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.SetDisableUXWUAccess,
                    true);
                break;
        }
    }

    partial void OnGetUpdatesAsSoonAsPossibleChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.IsContinuousInnovationOptedIn,
            value ? 1 : 0);
    }

    partial void OnRestartAsSoonAsPossibleChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.IsExpedited,
            value ? 1 : 0);
    }

    partial void OnAllowDriversInWindowsUpdateChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.ExcludeWUDriversInQualityUpdate,
            value ? 0 : 1);
    }

    partial void OnAllowOtherUpdatesThroughWUChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.AllowMUUpdateService,
            value ? 1 : 0);
    }

    partial void OnNotifyOnUpdateChanged(bool value)
    {
        if (_initializing)
            return;

        RegistrySettingsEngine.SetValue(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.RestartNotificationsAllowed2,
            value ? 1 : 0);
    }

    partial void OnHideSettingsPageChanged(bool value)
    {
        if (_initializing)
            return;

        const string pageId = "windowsupdate";
        const string hidePrefix = "hide:";
        const string showOnlyPrefix = "showonly:";

        string? current = RegistrySettingsEngine.GetValue<string>(
            RegistryHive.LocalMachine,
            RegistrySettingsCatalog.SettingsPageVisibility);

        if (string.IsNullOrWhiteSpace(current))
        {
            if (!value)
                return;

            RegistrySettingsEngine.SetValue(
                RegistryHive.LocalMachine,
                RegistrySettingsCatalog.SettingsPageVisibility,
                $"{hidePrefix}{pageId}", RegistryValueKind.String);

            return;
        }

        if (current.StartsWith(showOnlyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var pages = current[showOnlyPrefix.Length..]
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            if (value)
            {
                pages.RemoveAll(x => x.Equals(pageId, StringComparison.OrdinalIgnoreCase));

                // Never write an empty "showonly:" allowlist, which hides every Settings page.
                string updated = pages.Count == 0
                    ? $"{hidePrefix}{pageId}"
                    : $"{showOnlyPrefix}{string.Join(';', pages)}";

                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.SettingsPageVisibility,
                    updated, RegistryValueKind.String);
            }
            else if (!pages.Any(x => x.Equals(pageId, StringComparison.OrdinalIgnoreCase)))
            {
                pages.Add(pageId);
                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.SettingsPageVisibility,
                    $"{showOnlyPrefix}{string.Join(';', pages)}", RegistryValueKind.String);
            }

            return;
        }

        if (!current.StartsWith(hidePrefix, StringComparison.OrdinalIgnoreCase))
            return;

        var hiddenPages = current[hidePrefix.Length..]
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        hiddenPages.RemoveAll(x =>
            x.Equals(pageId, StringComparison.OrdinalIgnoreCase));

        if (value)
        {
            hiddenPages.Add(pageId);
        }

        if (hiddenPages.Count == 0)
        {
            RegistrySettingsEngine.DeleteValue(
                RegistryHive.LocalMachine,
                RegistrySettingsCatalog.SettingsPageVisibility);
        }
        else
        {
            RegistrySettingsEngine.SetValue(
                RegistryHive.LocalMachine,
                RegistrySettingsCatalog.SettingsPageVisibility,
                $"{hidePrefix}{string.Join(';', hiddenPages)}", RegistryValueKind.String);
        }
    }

    private static bool IsWindowsUpdateHidden(string? settingsPageVisibility)
    {
        if (string.IsNullOrWhiteSpace(settingsPageVisibility))
            return false;

        if (settingsPageVisibility.StartsWith("hide:", StringComparison.OrdinalIgnoreCase))
        {
            return settingsPageVisibility["hide:".Length..]
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains("windowsupdate", StringComparer.OrdinalIgnoreCase);
        }

        if (settingsPageVisibility.StartsWith("showonly:", StringComparison.OrdinalIgnoreCase))
        {
            return !settingsPageVisibility["showonly:".Length..]
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains("windowsupdate", StringComparer.OrdinalIgnoreCase);
        }

        return false;
    }

    #endregion

    #region UCPD

    [ObservableProperty] public partial bool IsUcpdEnabled { get; set; }

    partial void OnIsUcpdEnabledChanged(bool value)
    {
        if (_initializing)
            return;

        _ = Task.Run(() => ToggleUcpdAsync(value));
    }

    public void RefreshUcpdProperties()
    {
        if (!IsElevated)
            return;

        IsUcpdEnabled = GetIsUcpdEnabled();
    }

    public static bool GetIsUcpdEnabled()
    {
        return GetUcpdTask();
    }

    public static Task ToggleUcpdAsync(bool enabled)
    {
        if (!enabled)
        {
            StopService("UCPD");

            SetServiceStartup("UCPD", SERVICE_START_TYPE.SERVICE_DISABLED);
            ToggleUcpdTask(false);
        }
        else
        {
            SetServiceStartup("UCPD", SERVICE_START_TYPE.SERVICE_SYSTEM_START);
            ToggleUcpdTask(true);

            StartService("UCPD");
        }

        return Task.CompletedTask;
    }

    private static bool SetServiceStartup(string serviceName, SERVICE_START_TYPE startType)
    {
        using var schSCManager = PInvoke.OpenSCManager(null, null, 0);
        if (schSCManager.IsInvalid) return false;

        using var schService = PInvoke.OpenService(
            schSCManager,
            serviceName,
            0x0001 | 0x0002); // SERVICE_QUERY_CONFIG | SERVICE_CHANGE_CONFIG
        if (schService.IsInvalid) return false;

        bool success = PInvoke.ChangeServiceConfig(
            schService,
            ENUM_SERVICE_TYPE.SERVICE_NO_CHANGE,
            startType,
            SERVICE_ERROR.SERVICE_NO_CHANGE,
            null,
            null,
            out _,
            null,
            null,
            null,
            null);

        return success;
    }

    private static bool StopService(string serviceName)
    {
        using var schSCManager = PInvoke.OpenSCManager(null, null, 0);
        if (schSCManager.IsInvalid) return false;

        using var schService = PInvoke.OpenService(schSCManager, serviceName, 0x0020);
        if (schService.IsInvalid) return false;

        return PInvoke.ControlService(schService, 0x00000001, out _);
    }

    private static bool StartService(string serviceName)
    {
        using var schSCManager = PInvoke.OpenSCManager(null, null, 0);
        if (schSCManager.IsInvalid) return false;

        using var schService = PInvoke.OpenService(schSCManager, serviceName, 0x0010);
        if (schService.IsInvalid) return false;

        return PInvoke.StartService(schService);
    }

    public static unsafe bool GetUcpdTask()
    {
        HRESULT coInitResult = PInvoke.CoInitializeEx(null, COINIT.COINIT_MULTITHREADED);
        bool coInitialized = coInitResult.Succeeded;

        ITaskService* service = null;
        ITaskFolder* folder = null;
        ITaskFolder* folder2 = null;
        IRegisteredTask* task = null;
        nint rootBstr = 0;
        nint subfolderBstr = 0;
        nint taskNameBstr = 0;

        try
        {
            HRESULT hr = PInvoke.CoCreateInstance<ITaskService>(
                in *CLSID.CLSID_TaskScheduler,
                null,
                CLSCTX.CLSCTX_INPROC_SERVER | CLSCTX.CLSCTX_LOCAL_SERVER,
                out service);
            if (hr.Failed || service == null)
                return false;

            hr = service->Connect(default, default, default, default);
            if (hr.Failed)
                return false;

            rootBstr = Marshal.StringToBSTR("\\");
            hr = service->GetFolder(new BSTR((char*)rootBstr), &folder);
            if (hr.Failed || folder == null)
                return false;

            subfolderBstr = Marshal.StringToBSTR("Microsoft\\Windows\\AppxDeploymentClient");
            hr = folder->GetFolder(new BSTR((char*)subfolderBstr), &folder2);
            if (hr.Failed || folder2 == null)
                return false;

            taskNameBstr = Marshal.StringToBSTR("UCPD velocity");
            hr = folder2->GetTask(new BSTR((char*)taskNameBstr), &task);
            if (hr.Failed || task == null)
                return false;

            hr = task->get_Enabled(out VARIANT_BOOL currentEnabled);
            return hr.Succeeded && currentEnabled != VARIANT_BOOL.VARIANT_FALSE;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (taskNameBstr != 0) Marshal.FreeBSTR(taskNameBstr);
            if (subfolderBstr != 0) Marshal.FreeBSTR(subfolderBstr);
            if (rootBstr != 0) Marshal.FreeBSTR(rootBstr);
            if (task != null) task->Release();
            if (folder2 != null) folder2->Release();
            if (folder != null) folder->Release();
            if (service != null) service->Release();
            if (coInitialized) PInvoke.CoUninitialize();
        }
    }

    public static unsafe void ToggleUcpdTask(bool enabled)
    {
        HRESULT coInitResult = PInvoke.CoInitializeEx(null, COINIT.COINIT_MULTITHREADED);
        bool coInitialized = coInitResult.Succeeded;

        ITaskService* service = null;
        ITaskFolder* folder = null;
        ITaskFolder* folder2 = null;
        IRegisteredTask* task = null;
        nint rootBstr = 0;
        nint subfolderBstr = 0;
        nint taskNameBstr = 0;

        try
        {
            HRESULT hr = PInvoke.CoCreateInstance<ITaskService>(
                in *CLSID.CLSID_TaskScheduler,
                null,
                CLSCTX.CLSCTX_INPROC_SERVER | CLSCTX.CLSCTX_LOCAL_SERVER,
                out service);
            if (hr.Failed || service == null)
                return;

            hr = service->Connect(default, default, default, default);
            if (hr.Failed)
                return;

            rootBstr = Marshal.StringToBSTR("\\");
            hr = service->GetFolder(new BSTR((char*)rootBstr), &folder);
            if (hr.Failed || folder == null)
                return;

            subfolderBstr = Marshal.StringToBSTR("Microsoft\\Windows\\AppxDeploymentClient");
            hr = folder->GetFolder(new BSTR((char*)subfolderBstr), &folder2);
            if (hr.Failed || folder2 == null)
                return;

            taskNameBstr = Marshal.StringToBSTR("UCPD velocity");
            hr = folder2->GetTask(new BSTR((char*)taskNameBstr), &task);
            if (hr.Failed || task == null)
                return;

            hr = task->get_Enabled(out VARIANT_BOOL currentEnabled);
            if (hr.Failed)
                return;

            var targetState = enabled ? VARIANT_BOOL.VARIANT_TRUE : VARIANT_BOOL.VARIANT_FALSE;
            if (currentEnabled != targetState)
                _ = task->put_Enabled(targetState);
        }
        catch { }
        finally
        {
            if (taskNameBstr != 0) Marshal.FreeBSTR(taskNameBstr);
            if (subfolderBstr != 0) Marshal.FreeBSTR(subfolderBstr);
            if (rootBstr != 0) Marshal.FreeBSTR(rootBstr);
            if (task != null) task->Release();
            if (folder2 != null) folder2->Release();
            if (folder != null) folder->Release();
            if (service != null) service->Release();
            if (coInitialized) PInvoke.CoUninitialize();
        }
    }

    #endregion

    #region DMA

    [ObservableProperty] public partial bool IsEdgeUninstallable { get; set; }
    [ObservableProperty] public partial bool EdgeDefaultLock { get; set; }
    [ObservableProperty] public partial bool DefaultAppsExtraTypes { get; set; }
    [ObservableProperty] public partial bool XboxFullscreenExperience { get; set; }
    [ObservableProperty] public partial bool WidgetsDataRestriction { get; set; }
    [ObservableProperty] public partial bool ThirdPartyWidgetsDataRestriction { get; set; }
    [ObservableProperty] public partial bool SharedOddConsent { get; set; }
    [ObservableProperty] public partial bool WindowsCopilot { get; set; }
    [ObservableProperty] public partial bool AutomaticAppSignin { get; set; }
    [ObservableProperty] public partial bool FullscreenSetupPromotions { get; set; }
    [ObservableProperty] public partial bool SetupFlowPromotionalPages { get; set; }
    [ObservableProperty] public partial bool EdgePromotionOverrideDefaultBrowser { get; set; }
    [ObservableProperty] public partial bool CampaignSegmentTargeting { get; set; }
    [ObservableProperty] public partial bool PersonalizedOffers { get; set; }
    [ObservableProperty] public partial bool CopilotPwaPrepin { get; set; }
    [ObservableProperty] public partial bool AccountSyncConsent { get; set; }
    [ObservableProperty] public partial bool StartExperiencesUninstallable { get; set; }
    [ObservableProperty] public partial bool PrivacyUxModifiedLayout { get; set; }
    [ObservableProperty] public partial bool RecommendedActions { get; set; }
    [ObservableProperty] public partial bool StoreRegionSpecificOptions { get; set; }

    [ObservableProperty] public partial int DMAIndex { get; set; }

    private void OnDmaFlagToggled(string guid, bool targetPolicyEnabled)
    {
        if (_initializing)
            return;

        DMAService.ToggleDmaFeature(guid, targetPolicyEnabled);
        UpdateDMAIndexFromState();
    }

    partial void OnIsEdgeUninstallableChanged(bool value) => OnDmaFlagToggled(DMAService.EDGE_UNINSTALLABLE, value);
    partial void OnEdgeDefaultLockChanged(bool value) => OnDmaFlagToggled(DMAService.EDGE_DEFAULT_LOCK, !value);
    partial void OnDefaultAppsExtraTypesChanged(bool value) => OnDmaFlagToggled(DMAService.DEFAULT_APPS_EXTRA_TYPES, value);
    partial void OnXboxFullscreenExperienceChanged(bool value) => OnDmaFlagToggled(DMAService.XBOX_FULLSCREEN_EXPERIENCE, value);
    partial void OnWidgetsDataRestrictionChanged(bool value) => OnDmaFlagToggled(DMAService.WIDGETS_DATA_RESTRICTION, value);
    partial void OnThirdPartyWidgetsDataRestrictionChanged(bool value) => OnDmaFlagToggled(DMAService.THIRD_PARTY_WIDGETS_DATA_RESTRICTION, value);
    partial void OnSharedOddConsentChanged(bool value) => OnDmaFlagToggled(DMAService.SHARED_ODD_CONSENT, value);
    partial void OnWindowsCopilotChanged(bool value) => OnDmaFlagToggled(DMAService.WINDOWS_COPILOT, !value);
    partial void OnAutomaticAppSigninChanged(bool value) => OnDmaFlagToggled(DMAService.AUTOMATIC_APP_SIGNIN, !value);
    partial void OnFullscreenSetupPromotionsChanged(bool value) => OnDmaFlagToggled(DMAService.FULLSCREEN_SETUP_PROMOTIONS, !value);
    partial void OnSetupFlowPromotionalPagesChanged(bool value) => OnDmaFlagToggled(DMAService.SETUP_FLOW_PROMOTIONAL_PAGES, !value);
    partial void OnEdgePromotionOverrideDefaultBrowserChanged(bool value) => OnDmaFlagToggled(DMAService.EDGE_PROMOTION_OVERRIDE_DEFAULT_BROWSER, !value);
    partial void OnCampaignSegmentTargetingChanged(bool value) => OnDmaFlagToggled(DMAService.CAMPAIGN_SEGMENT_TARGETING, !value);
    partial void OnPersonalizedOffersChanged(bool value) => OnDmaFlagToggled(DMAService.PERSONALIZED_OFFERS, !value);
    partial void OnCopilotPwaPrepinChanged(bool value) => OnDmaFlagToggled(DMAService.COPILOT_PWA_PREPIN, !value);
    partial void OnAccountSyncConsentChanged(bool value) => OnDmaFlagToggled(DMAService.ACCOUNT_SYNC_CONSENT, value);
    partial void OnStartExperiencesUninstallableChanged(bool value) => OnDmaFlagToggled(DMAService.START_EXPERIENCES_UNINSTALLABLE, value);
    partial void OnPrivacyUxModifiedLayoutChanged(bool value) => OnDmaFlagToggled(DMAService.PRIVACY_UX_MODIFIED_LAYOUT, value);
    partial void OnRecommendedActionsChanged(bool value) => OnDmaFlagToggled(DMAService.RECOMMENDED_ACTIONS, !value);
    partial void OnStoreRegionSpecificOptionsChanged(bool value) => OnDmaFlagToggled(DMAService.STORE_REGION_SPECIFIC_OPTIONS, value);

    partial void OnDMAIndexChanged(int value)
    {
        if (_initializing)
            return;

        int calculatedIndex = GetCalculatedIndex();

        if (value != calculatedIndex)
        {
            switch (value)
            {
                case 0: // Disable / Remove all
                    SetAllFeatures(false);
                    break;
                case 2: // Enable / Apply all
                    SetAllFeatures(true);
                    break;
            }

            RefreshDMAProperties();
        }
    }

    private static void SetAllFeatures(bool state)
    {
        var updates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            [DMAService.EDGE_UNINSTALLABLE] = state,
            [DMAService.EDGE_DEFAULT_LOCK] = !state,
            [DMAService.DEFAULT_APPS_EXTRA_TYPES] = state,
            [DMAService.XBOX_FULLSCREEN_EXPERIENCE] = state,
            [DMAService.WIDGETS_DATA_RESTRICTION] = state,
            [DMAService.THIRD_PARTY_WIDGETS_DATA_RESTRICTION] = state,
            [DMAService.SHARED_ODD_CONSENT] = state,
            [DMAService.WINDOWS_COPILOT] = !state,
            [DMAService.AUTOMATIC_APP_SIGNIN] = !state,
            [DMAService.FULLSCREEN_SETUP_PROMOTIONS] = !state,
            [DMAService.SETUP_FLOW_PROMOTIONAL_PAGES] = !state,
            [DMAService.EDGE_PROMOTION_OVERRIDE_DEFAULT_BROWSER] = !state,
            [DMAService.CAMPAIGN_SEGMENT_TARGETING] = !state,
            [DMAService.PERSONALIZED_OFFERS] = !state,
            [DMAService.COPILOT_PWA_PREPIN] = !state,
            [DMAService.ACCOUNT_SYNC_CONSENT] = state,
            [DMAService.START_EXPERIENCES_UNINSTALLABLE] = state,
            [DMAService.PRIVACY_UX_MODIFIED_LAYOUT] = state,
            [DMAService.RECOMMENDED_ACTIONS] = !state,
            [DMAService.STORE_REGION_SPECIFIC_OPTIONS] = state,
        };

        DMAService.ToggleDmaFeatures(updates);
    }

    public void RefreshDMAProperties()
    {
        if (!IsElevated)
            return;

        var states = DMAService.ReadAllDmaFeatureStates();
        bool wasInitializing = _initializing;
        _initializing = true;
        try
        {
            ApplyDmaStates(states);
        }
        finally
        {
            _initializing = wasInitializing;
        }
    }

    private void ApplyDmaStates(Dictionary<string, bool> states)
    {
        _presentDmaFlags = new HashSet<string>(states.Keys, StringComparer.OrdinalIgnoreCase);

        bool Get(string guid, bool inverted) =>
            states.TryGetValue(guid, out bool enabled) && (inverted ? !enabled : enabled);

        IsEdgeUninstallable = Get(DMAService.EDGE_UNINSTALLABLE, false);
        EdgeDefaultLock = Get(DMAService.EDGE_DEFAULT_LOCK, true);
        DefaultAppsExtraTypes = Get(DMAService.DEFAULT_APPS_EXTRA_TYPES, false);
        XboxFullscreenExperience = Get(DMAService.XBOX_FULLSCREEN_EXPERIENCE, false);
        WidgetsDataRestriction = Get(DMAService.WIDGETS_DATA_RESTRICTION, false);
        ThirdPartyWidgetsDataRestriction = Get(DMAService.THIRD_PARTY_WIDGETS_DATA_RESTRICTION, false);
        SharedOddConsent = Get(DMAService.SHARED_ODD_CONSENT, false);
        WindowsCopilot = Get(DMAService.WINDOWS_COPILOT, true);
        AutomaticAppSignin = Get(DMAService.AUTOMATIC_APP_SIGNIN, true);
        FullscreenSetupPromotions = Get(DMAService.FULLSCREEN_SETUP_PROMOTIONS, true);
        SetupFlowPromotionalPages = Get(DMAService.SETUP_FLOW_PROMOTIONAL_PAGES, true);
        EdgePromotionOverrideDefaultBrowser = Get(DMAService.EDGE_PROMOTION_OVERRIDE_DEFAULT_BROWSER, true);
        CampaignSegmentTargeting = Get(DMAService.CAMPAIGN_SEGMENT_TARGETING, true);
        PersonalizedOffers = Get(DMAService.PERSONALIZED_OFFERS, true);
        CopilotPwaPrepin = Get(DMAService.COPILOT_PWA_PREPIN, true);
        AccountSyncConsent = Get(DMAService.ACCOUNT_SYNC_CONSENT, false);
        StartExperiencesUninstallable = Get(DMAService.START_EXPERIENCES_UNINSTALLABLE, false);
        PrivacyUxModifiedLayout = Get(DMAService.PRIVACY_UX_MODIFIED_LAYOUT, false);
        RecommendedActions = Get(DMAService.RECOMMENDED_ACTIONS, true);
        StoreRegionSpecificOptions = Get(DMAService.STORE_REGION_SPECIFIC_OPTIONS, false);

        DMAIndex = GetCalculatedIndex();
    }

    private void UpdateDMAIndexFromState()
    {
        bool wasInitializing = _initializing;
        _initializing = true;
        try
        {
            DMAIndex = GetCalculatedIndex();
        }
        finally
        {
            _initializing = wasInitializing;
        }
    }

    private int GetCalculatedIndex()
    {
        (string Guid, bool Value)[] flags =
        [
            (DMAService.EDGE_UNINSTALLABLE, IsEdgeUninstallable),
            (DMAService.EDGE_DEFAULT_LOCK, EdgeDefaultLock),
            (DMAService.DEFAULT_APPS_EXTRA_TYPES, DefaultAppsExtraTypes),
            (DMAService.XBOX_FULLSCREEN_EXPERIENCE, XboxFullscreenExperience),
            (DMAService.WIDGETS_DATA_RESTRICTION, WidgetsDataRestriction),
            (DMAService.THIRD_PARTY_WIDGETS_DATA_RESTRICTION, ThirdPartyWidgetsDataRestriction),
            (DMAService.SHARED_ODD_CONSENT, SharedOddConsent),
            (DMAService.WINDOWS_COPILOT, WindowsCopilot),
            (DMAService.AUTOMATIC_APP_SIGNIN, AutomaticAppSignin),
            (DMAService.FULLSCREEN_SETUP_PROMOTIONS, FullscreenSetupPromotions),
            (DMAService.SETUP_FLOW_PROMOTIONAL_PAGES, SetupFlowPromotionalPages),
            (DMAService.EDGE_PROMOTION_OVERRIDE_DEFAULT_BROWSER, EdgePromotionOverrideDefaultBrowser),
            (DMAService.CAMPAIGN_SEGMENT_TARGETING, CampaignSegmentTargeting),
            (DMAService.PERSONALIZED_OFFERS, PersonalizedOffers),
            (DMAService.COPILOT_PWA_PREPIN, CopilotPwaPrepin),
            (DMAService.ACCOUNT_SYNC_CONSENT, AccountSyncConsent),
            (DMAService.START_EXPERIENCES_UNINSTALLABLE, StartExperiencesUninstallable),
            (DMAService.PRIVACY_UX_MODIFIED_LAYOUT, PrivacyUxModifiedLayout),
            (DMAService.RECOMMENDED_ACTIONS, RecommendedActions),
            (DMAService.STORE_REGION_SPECIFIC_OPTIONS, StoreRegionSpecificOptions),
        ];

        bool anyPresent = false;
        bool allOff = true;
        bool allOn = true;

        foreach (var (guid, val) in flags)
        {
            if (!_presentDmaFlags.Contains(guid))
                continue;

            anyPresent = true;
            if (val) allOff = false;
            else allOn = false;
        }

        if (!anyPresent || allOff) return 0;
        if (allOn) return 2;
        return 1;
    }

    #endregion
}