// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Rebound.Core.Environment;
using Rebound.Core.Native.Helpers;
using Rebound.Core.Native.Wrappers;
using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Rebound.ControlPanel.ViewModels;

internal class EnvironmentVariable
{
    public string Variable { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public RegistryValueKind ValueKind { get; set; } = RegistryValueKind.String;
}

internal partial class EnvironmentVariablesViewModel : ObservableObject
{
    private const string UserSubKey = "Environment";
    private const string SystemSubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    public ObservableCollection<EnvironmentVariable> UserVariables = [];

    public ObservableCollection<EnvironmentVariable> SystemVariables = [];

    [ObservableProperty] public partial int SelectedUserVariable { get; set; } = 0;

    [ObservableProperty] public partial int SelectedSystemVariable { get; set; } = 0;

    [ObservableProperty] public partial bool IsAdmin { get; set; }

    public EnvironmentVariablesViewModel()
    {
        IsAdmin = ApplicationEnvironment.IsRunningAsAdmin();
        UserVariables.CollectionChanged += CollectionChanged;
        SystemVariables.CollectionChanged += CollectionChanged;
        RefreshVariables();
    }

    private void CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (UserVariables.Count == 0)
            SelectedUserVariable = -1;
        else if (SelectedUserVariable < 0 || SelectedUserVariable >= UserVariables.Count)
            SelectedUserVariable = 0;

        if (SystemVariables.Count == 0)
            SelectedSystemVariable = -1;
        else if (SelectedSystemVariable < 0 || SelectedSystemVariable >= SystemVariables.Count)
            SelectedSystemVariable = 0;
    }

    partial void OnSelectedUserVariableChanged(int value)
    {
        if (UserVariables.Count == 0)
        {
            if (value != -1) SelectedUserVariable = -1;
        }
        else if (value < 0 || value >= UserVariables.Count)
        {
            SelectedUserVariable = 0;
        }
    }

    partial void OnSelectedSystemVariableChanged(int value)
    {
        if (SystemVariables.Count == 0)
        {
            if (value != -1) SelectedSystemVariable = -1;
        }
        else if (value < 0 || value >= SystemVariables.Count)
        {
            SelectedSystemVariable = 0;
        }
    }

    private void RefreshVariables()
    {
        UserVariables.Clear();
        SystemVariables.Clear();

        LoadScopeVariables(EnvironmentScope.User, UserVariables);
        LoadScopeVariables(EnvironmentScope.System, SystemVariables);
    }

    private static void LoadScopeVariables(EnvironmentScope scope, ObservableCollection<EnvironmentVariable> target)
    {
        using var key = OpenScopeKey(scope, writable: false);
        if (key == null)
            return;

        foreach (var name in key.GetValueNames())
        {
            var kind = key.GetValueKind(name);
            if (kind is not RegistryValueKind.String and not RegistryValueKind.ExpandString)
                continue;

            var value = key.GetValue(name, string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
            target.Add(new EnvironmentVariable
            {
                Variable = name,
                Value = value,
                ValueKind = kind
            });
        }
    }

    private static RegistryKey? OpenScopeKey(EnvironmentScope scope, bool writable)
        => scope == EnvironmentScope.User
            ? Registry.CurrentUser.OpenSubKey(UserSubKey, writable)
            : Registry.LocalMachine.OpenSubKey(SystemSubKey, writable);

    public static RegistryValueKind DetermineNewValueKind(string value)
    {
        int first = value.IndexOf('%');
        while (first >= 0 && first + 1 < value.Length)
        {
            int next = value.IndexOf('%', first + 1);
            if (next > first + 1)
            {
                bool hasWhitespace = false;
                for (int i = first + 1; i < next; i++)
                {
                    if (char.IsWhiteSpace(value[i]))
                    {
                        hasWhitespace = true;
                        break;
                    }
                }
                if (!hasWhitespace)
                    return RegistryValueKind.ExpandString;
            }
            if (next < 0)
                break;
            first = next;
        }

        return RegistryValueKind.String;
    }

    public static bool DeleteRegistryVariable(string name, EnvironmentScope scope)
    {
        using var key = OpenScopeKey(scope, writable: true);
        if (key == null)
            return false;

        key.DeleteValue(name, throwOnMissingValue: false);
        return true;
    }

    public static bool SetRegistryVariable(string name, string value, RegistryValueKind kind, EnvironmentScope scope)
    {
        using var key = OpenScopeKey(scope, writable: true);
        if (key == null)
            return false;

        var safeKind = kind is RegistryValueKind.ExpandString or RegistryValueKind.String
            ? kind
            : RegistryValueKind.String;
        key.SetValue(name, value, safeKind);
        return true;
    }

    public static bool RenameOrUpdateRegistryVariable(
        string oldName,
        string newName,
        string newValue,
        string oldValue,
        RegistryValueKind kind,
        EnvironmentScope scope)
    {
        using var key = OpenScopeKey(scope, writable: true);
        if (key == null)
            return false;

        var safeKind = kind is RegistryValueKind.ExpandString or RegistryValueKind.String
            ? kind
            : RegistryValueKind.String;

        if (string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            key.SetValue(newName, newValue, safeKind);
            return true;
        }

        if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
        {
            // Case-only rename on a case-insensitive registry key: keep old value in memory so we can restore on write failure.
            key.DeleteValue(oldName, throwOnMissingValue: false);
            try
            {
                key.SetValue(newName, newValue, safeKind);
                return true;
            }
            catch
            {
                try { key.SetValue(oldName, oldValue, safeKind); } catch { }
                throw;
            }
        }

        // Different name: write the new value before deleting the old value to prevent data loss on write failure.
        key.SetValue(newName, newValue, safeKind);
        key.DeleteValue(oldName, throwOnMissingValue: false);
        return true;
    }

    public static Task NotifyEnvironmentChangedAsync()
    {
        return Task.Run(() =>
        {
            unsafe
            {
                using StringPtr lpEnv = "Environment";
                _ = SendMessageTimeoutW(
                    HWND.HWND_BROADCAST,
                    WM.WM_SETTINGCHANGE,
                    0,
                    (nint)lpEnv.GetVoid(),
                    SMTO_ABORTIFHUNG,
                    5000,
                    null);
            }
        });
    }
}