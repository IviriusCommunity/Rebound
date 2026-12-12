// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Rebound.Core.Environment;
using Rebound.Core.Native.Windows;
using Rebound.Forge;
using Rebound.Forge.Engines;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Rebound.ControlPanel.ViewModels;

internal partial class BootAndBsodConfigurationViewModel : ObservableObject
{
    private const string AutoPagefileMarker = @"?:\pagefile.sys";
    private bool _suppressPropertyChanges;

    [ObservableProperty] public partial bool IsElevated { get; set; }

    [ObservableProperty] public partial int ProcessorScheduling { get; set; }

    [ObservableProperty] public partial int PagefileMode { get; set; }

    [ObservableProperty] public partial bool IsPagefileModeCustom { get; set; }

    [ObservableProperty] public partial string PagefileSize { get; set; } = string.Empty;

    [ObservableProperty] public partial int Timeout { get; set; }

    [ObservableProperty] public partial bool NoGuiBoot { get; set; }

    [ObservableProperty] public partial bool BootLog { get; set; }

    [ObservableProperty] public partial bool BaseVideo { get; set; }

    [ObservableProperty] public partial bool OsBootInfo { get; set; }

    [ObservableProperty] public partial bool AutoRestart { get; set; }

    [ObservableProperty] public partial bool LogEvent { get; set; }

    [ObservableProperty] public partial int DumpType { get; set; }

    [ObservableProperty] public partial string DumpDirectory { get; set; } = @"%SystemRoot%\Minidump";

    [ObservableProperty] public partial bool RequiresRestart { get; set; }

    private static readonly (string Name, long Factor)[] Units =
    [
        ("PB", 1024L * 1024 * 1024 * 1024 * 1024),
        ("TB", 1024L * 1024 * 1024 * 1024),
        ("GB", 1024L * 1024 * 1024),
        ("MB", 1024L * 1024),
        ("KB", 1024L),
        ("B", 1)
    ];

    public BootAndBsodConfigurationViewModel()
    {
        // Properties
        IsElevated = ApplicationEnvironment.IsRunningAsAdmin();

        if (IsElevated)
        {
            // Processor scheduling
            ProcessorScheduling = RegistrySettingsEngine.GetValue<int>(
                RegistryHive.LocalMachine,
                RegistrySettingsCatalog.ProcessorScheduling) switch
            {
                0x26 => 0,
                0x18 => 1,
                _ => 0
            };

            // Pagefile config: Windows stores "?:\pagefile.sys" in PagingFiles when system-managed
            var pagingFiles = RegistrySettingsEngine.GetValue<string[]>(
                RegistryHive.LocalMachine,
                RegistrySettingsCatalog.PagingFiles);

            bool isAuto = pagingFiles != null && pagingFiles.Any(IsAutoPagefileEntry);

            if (isAuto)
            {
                PagefileMode = 0; // Auto
            }
            else if (pagingFiles == null || pagingFiles.Length == 0)
            {
                PagefileMode = 1; // No pagefile
            }
            else
            {
                PagefileMode = 2; // Custom
            }

            if (PagefileMode == 2 && pagingFiles?.Length > 0)
            {
                var parts = pagingFiles[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 &&
                    long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb) &&
                    mb > 0)
                {
                    PagefileSize = ToHumanReadable(mb * 1024L * 1024L);
                }
            }

            IsPagefileModeCustom = PagefileMode == 2;

            // Boot parameters from BCD
            LoadBcdSettings();

            // BSoD
            AutoRestart = RegistrySettingsEngine.GetBool(
                RegistryHive.LocalMachine,
                RegistrySettingsCatalog.AutoReboot);

            LogEvent = RegistrySettingsEngine.GetBool(
                RegistryHive.LocalMachine,
                RegistrySettingsCatalog.LogEvent);

            // Dump type
            DumpType = RegistrySettingsEngine.GetValue<int>(
                RegistryHive.LocalMachine,
                RegistrySettingsCatalog.CrashDumpEnabled) switch
            {
                0 => 0,
                1 => 1,
                2 => 2,
                3 => 3,
                7 => 4,
                _ => 3,
            };

            // Dump directory (read unexpanded so %SystemRoot%\Minidump is preserved)
            using (var crashKey = Registry.LocalMachine.OpenSubKey(RegistrySettingsCatalog.MinidumpDir.KeyPath!))
            {
                DumpDirectory = crashKey?.GetValue(
                    RegistrySettingsCatalog.MinidumpDir.ValueName!,
                    @"%SystemRoot%\Minidump",
                    RegistryValueOptions.DoNotExpandEnvironmentNames) as string
                    ?? @"%SystemRoot%\Minidump";
            }
        }

        PropertyChanged += BootAndBsodConfigurationViewModel_PropertyChanged;
    }

    private void BootAndBsodConfigurationViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_suppressPropertyChanges)
            return;

        switch (e.PropertyName)
        {
            case nameof(RequiresRestart):
            case nameof(IsPagefileModeCustom):
            case nameof(IsElevated):
                return;

            // Processor scheduling
            case nameof(ProcessorScheduling):
                {
                    RegistrySettingsEngine.SetValue(
                        RegistryHive.LocalMachine,
                        RegistrySettingsCatalog.ProcessorScheduling,
                        ProcessorScheduling switch
                        {
                            0 => 0x26,
                            1 => 0x18,
                            _ => 0x26
                        });
                    break;
                }

            // Pagefile config
            case nameof(PagefileMode):
                {
                    switch (PagefileMode)
                    {
                        case 0: // Auto
                            RegistrySettingsEngine.SetValue<string[]>(
                                RegistryHive.LocalMachine,
                                RegistrySettingsCatalog.PagingFiles,
                                [AutoPagefileMarker],
                                RegistryValueKind.MultiString);
                            break;

                        case 1: // None
                            RegistrySettingsEngine.SetValue<string[]>(
                                RegistryHive.LocalMachine,
                                RegistrySettingsCatalog.PagingFiles,
                                [],
                                RegistryValueKind.MultiString);
                            break;

                        case 2: // Custom
                            {
                                var pagingFiles = RegistrySettingsEngine.GetValue<string[]>(
                                    RegistryHive.LocalMachine,
                                    RegistrySettingsCatalog.PagingFiles);

                                var firstCustom = pagingFiles?.FirstOrDefault(p => !IsAutoPagefileEntry(p));
                                if (firstCustom != null)
                                {
                                    var parts = firstCustom.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                    if (parts.Length >= 3 &&
                                        long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb) &&
                                        mb > 0)
                                    {
                                        _suppressPropertyChanges = true;
                                        try
                                        {
                                            PagefileSize = ToHumanReadable(mb * 1024L * 1024L);
                                        }
                                        finally
                                        {
                                            _suppressPropertyChanges = false;
                                        }
                                    }
                                }

                                break;
                            }
                    }
                    IsPagefileModeCustom = PagefileMode == 2;
                    break;
                }
            // Pagefile size
            case nameof(PagefileSize):
                {
                    if (PagefileMode != 2)
                        return;

                    if (!TryParseToBytes(PagefileSize, out var bytes))
                        return;

                    var mb = BytesToMB(bytes);
                    if (mb < 16)
                        return;

                    var existing = RegistrySettingsEngine.GetValue<string[]>(
                        RegistryHive.LocalMachine,
                        RegistrySettingsCatalog.PagingFiles) ?? [];

                    var preservedEntries = existing
                        .Where(entry => !string.IsNullOrWhiteSpace(entry) && !IsAutoPagefileEntry(entry))
                        .ToList();

                    string systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                    string primaryPath = Path.Combine(systemDrive, "pagefile.sys");

                    if (preservedEntries.Count > 0)
                    {
                        var firstParts = preservedEntries[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (firstParts.Length >= 1)
                            primaryPath = firstParts[0];

                        preservedEntries[0] = string.Create(CultureInfo.InvariantCulture, $"{primaryPath} {mb} {mb}");
                    }
                    else
                    {
                        preservedEntries.Add(string.Create(CultureInfo.InvariantCulture, $"{primaryPath} {mb} {mb}"));
                    }

                    RegistrySettingsEngine.SetValue<string[]>(
                        RegistryHive.LocalMachine,
                        RegistrySettingsCatalog.PagingFiles,
                        preservedEntries.ToArray(),
                        RegistryValueKind.MultiString);

                    break;
                }
            case nameof(Timeout):
                {
                    int clamped = Math.Clamp(Timeout, 0, 999);
                    RunBcdEdit("/timeout", clamped.ToString(CultureInfo.InvariantCulture));
                    break;
                }
            case nameof(NoGuiBoot):
                SetBcdFlag("quietboot", NoGuiBoot);
                break;

            case nameof(BootLog):
                SetBcdFlag("bootlog", BootLog);
                break;

            case nameof(BaseVideo):
                SetBcdFlag("vga", BaseVideo);
                break;

            case nameof(OsBootInfo):
                SetBcdFlag("sos", OsBootInfo);
                break;

            case nameof(AutoRestart):
                RegistrySettingsEngine.SetBool(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.AutoReboot,
                    AutoRestart);
                break;

            case nameof(LogEvent):
                RegistrySettingsEngine.SetBool(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.LogEvent,
                    LogEvent);
                break;

            case nameof(DumpType):
                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.CrashDumpEnabled,
                    DumpType switch
                    {
                        0 => 0,
                        1 => 1,
                        2 => 2,
                        3 => 3,
                        4 => 7,
                        _ => 3,
                    });
                break;

            case nameof(DumpDirectory):
                RegistrySettingsEngine.SetValue(
                    RegistryHive.LocalMachine,
                    RegistrySettingsCatalog.MinidumpDir,
                    DumpDirectory,
                    RegistryValueKind.ExpandString);
                break;
        }

        RequiresRestart = true;
    }

    [RelayCommand]
    public static async Task RestartAsync()
    {
        if (App.MainWindow?.Content?.XamlRoot is { } xamlRoot)
        {
            var dialog = new ContentDialog
            {
                Title = "Restart your PC?",
                Content = "Save any open work before restarting. Unsaved changes in other apps may be lost.",
                PrimaryButtonText = "Restart now",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = xamlRoot
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
        }

        Shutdown.RestartNow(false);
    }

    #region Helpers

    private static bool IsAutoPagefileEntry(string entry)
        => entry.TrimStart().StartsWith(@"?\", StringComparison.Ordinal) ||
           entry.TrimStart().StartsWith(@"?:", StringComparison.Ordinal);

    private void LoadBcdSettings()
    {
        var bootmgr = ParseBcdEnum("{bootmgr}");
        if (bootmgr.TryGetValue("timeout", out var timeoutStr) &&
            int.TryParse(timeoutStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            Timeout = Math.Clamp(seconds, 0, 999);
        }

        var current = ParseBcdEnum("{current}");
        NoGuiBoot = IsBcdFlagEnabled(current, "quietboot");
        BootLog = IsBcdFlagEnabled(current, "bootlog");
        BaseVideo = IsBcdFlagEnabled(current, "vga");
        OsBootInfo = IsBcdFlagEnabled(current, "sos");
    }

    private static readonly HashSet<string> TruthyBcdValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "Yes", "On", "True", "1",
        "Ja", "Oui", "Sim", "Sí", "Si", "Sì", "Да", "はい", "是",
        "예", "Tak", "Так", "Ano", "Áno", "Evet", "Kyllä", "Igen",
        "Da", "Ναι", "نعم", "כן", "ใช่", "Có", "Ya"
    };

    private static void SetBcdFlag(string flagName, bool enabled)
    {
        if (enabled)
            RunBcdEdit("/set", "{current}", flagName, "on");
        else
            RunBcdEdit("/deletevalue", "{current}", flagName);
    }

    private static bool IsBcdFlagEnabled(Dictionary<string, string> bcdValues, string key)
        => bcdValues.TryGetValue(key, out var val) && TruthyBcdValues.Contains(val.Trim());

    private static Dictionary<string, string> ParseBcdEnum(string identifier)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var output = RunBcdEdit("/enum", identifier);
        if (string.IsNullOrWhiteSpace(output))
            return result;

        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            int firstSpace = line.IndexOf(' ');
            if (firstSpace <= 0)
                continue;

            string key = line[..firstSpace].Trim();
            string value = line[firstSpace..].Trim();
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(value))
                result.TryAdd(key, value);
        }

        return result;
    }

    private static string? RunBcdEdit(params string[] arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "bcdedit.exe"),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };

            foreach (var arg in arguments)
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process == null)
                return null;

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return process.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    public static bool TryParseToBytes(string input, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        input = input.Trim();

        foreach (var unit in Units)
        {
            if (!input.EndsWith(unit.Name, StringComparison.OrdinalIgnoreCase))
                continue;

            var numberPart = input[..^unit.Name.Length].Trim();

            if (double.TryParse(numberPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && double.IsFinite(value)
                && value > 0)
            {
                double product = value * unit.Factor;
                if (!double.IsFinite(product) || product <= 0 || product > long.MaxValue)
                    return false;

                bytes = (long)product;
                return true;
            }

            return false;
        }

        // raw bytes fallback
        return long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes) && bytes > 0;
    }

    public static string ToHumanReadable(long bytes)
    {
        foreach (var unit in Units)
        {
            if (bytes >= unit.Factor)
            {
                var value = (double)bytes / unit.Factor;
                return string.Create(CultureInfo.InvariantCulture, $"{value:0.##} {unit.Name}");
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    public static long BytesToMB(long bytes) => bytes / (1024 * 1024);

    #endregion
}
