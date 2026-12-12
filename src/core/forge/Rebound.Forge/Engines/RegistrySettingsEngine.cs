// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32;

namespace Rebound.Forge.Engines;

/// <summary>
/// Helper class for managing registry stored settings inside Windows.
/// </summary>
public static class RegistrySettingsEngine
{
    public static T? GetValue<T>(RegistryHive hive, string keyPath, string valueName, T? defaultValue = default)
    {
        using var key = OpenHive(hive).OpenSubKey(keyPath);
        return key?.GetValue(valueName, defaultValue) is T value ? value : defaultValue;
    }

    public static T? GetValue<T>(RegistryHive hive, RegistrySetting registrySetting, T? defaultValue = default)
        => GetValue(hive, registrySetting?.KeyPath!, registrySetting?.ValueName!, defaultValue);

    public static bool SetValue<T>(
        RegistryHive hive,
        string keyPath,
        string valueName,
        T value,
        RegistryValueKind kind = RegistryValueKind.DWord)
    {
        EnsureKeyExists(hive, keyPath);
        using var key = OpenHive(hive).CreateSubKey(keyPath);

        if (key == null)
            return false;

        key.SetValue(valueName, value!, kind);
        return true;
    }

    public static bool DeleteValue(RegistryHive hive, RegistrySetting registrySetting)
        => DeleteValue(hive, registrySetting?.KeyPath!, registrySetting?.ValueName!);

    public static bool DeleteValue(RegistryHive hive, string keyPath, string valueName)
    {
        using var key = OpenHive(hive).OpenSubKey(keyPath, writable: true);
        if (key == null) return false;
        key.DeleteValue(valueName, false);
        return true;
    }

    public static bool SetValue<T>(RegistryHive hive, RegistrySetting registrySetting, T value, RegistryValueKind kind = RegistryValueKind.DWord)
        => SetValue(hive, registrySetting?.KeyPath!, registrySetting?.ValueName!, value, kind);

    public static bool SetString(RegistryHive hive, RegistrySetting registrySetting, string value, RegistryValueKind kind = RegistryValueKind.String)
        => SetValue(hive, registrySetting?.KeyPath!, registrySetting?.ValueName!, value, kind);

    public static bool GetBool(RegistryHive hive, string keyPath, string valueName, bool defaultValue = false)
        => (GetValue(hive, keyPath, valueName, defaultValue ? 1 : 0)) != 0;

    public static bool GetBool(RegistryHive hive, RegistrySetting registrySetting, bool defaultValue = false)
        => (GetValue(hive, registrySetting, defaultValue ? 1 : 0)) != 0;

    public static bool SetBool(RegistryHive hive, string keyPath, string valueName, bool value)
        => SetValue(hive, keyPath, valueName, value ? 1 : 0);

    public static bool SetBool(RegistryHive hive, RegistrySetting registrySetting, bool value)
        => SetValue(hive, registrySetting, value ? 1 : 0);

    public static void EnsureKeyExists(RegistryHive hive, string keyPath)
    {
        using var key = OpenHive(hive).OpenSubKey(keyPath, writable: true);
        if (key == null)
        {
            using var created = OpenHive(hive).CreateSubKey(keyPath);
        }
    }

    private static RegistryKey OpenHive(RegistryHive hive) => hive switch
    {
        RegistryHive.LocalMachine => Registry.LocalMachine,
        RegistryHive.CurrentUser => Registry.CurrentUser,
        _ => Registry.LocalMachine
    };
}