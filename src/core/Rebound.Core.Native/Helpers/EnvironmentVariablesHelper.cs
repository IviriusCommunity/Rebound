// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core.Native.Wrappers;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;
using static TerraFX.Interop.Windows.ERROR;

namespace Rebound.Core.Native.Helpers;

public enum EnvironmentScope
{
    User,
    System
}

public static class EnvironmentVariablesHelper
{
    private const string UserSubKey = "Environment";
    private const string SystemSubKey = @"System\CurrentControlSet\Control\Session Manager\Environment";

    /// <summary>
    /// Gets a persistent environment variable from the specified scope.
    /// </summary>
    public static unsafe string? GetVariable(string name, EnvironmentScope scope)
    {
        HKEY hKeyRoot = scope == EnvironmentScope.User ? HKEY.HKEY_CURRENT_USER : HKEY.HKEY_LOCAL_MACHINE;
        string subKey = scope == EnvironmentScope.User ? UserSubKey : SystemSubKey;

        using StringPtr lpSubKey = subKey;
        using StringPtr lpValueName = name;

        HKEY hKey = default;

        // Open the registry key (we all love it when some functions in Windows don't return HRESULT)
        var status = RegOpenKeyExW(hKeyRoot, lpSubKey.GetChars(), 0, KEY.KEY_READ, &hKey);
        if (status != ERROR_SUCCESS) 
            return null;

        try
        {
            uint type = 0;
            uint cbData = 0;

            status = RegQueryValueExW(hKey, lpValueName.GetChars(), null, &type, null, &cbData);
            if (status == ERROR_FILE_NOT_FOUND)
                return null;
            if (status is not ERROR_SUCCESS and not ERROR_MORE_DATA)
                return null;
            if (type != REG.REG_SZ && type != REG.REG_EXPAND_SZ)
                return null;
            if (cbData == 0)
                return string.Empty;

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var allocatedBytes = cbData;
                byte* pBuffer = (byte*)NativeMemory.Alloc(allocatedBytes);
                try
                {
                    status = RegQueryValueExW(hKey, lpValueName.GetChars(), null, &type, pBuffer, &cbData);
                    if (status == ERROR_MORE_DATA)
                        continue;
                    if (status != ERROR_SUCCESS || (type != REG.REG_SZ && type != REG.REG_EXPAND_SZ))
                        return null;

                    return new string((char*)pBuffer, 0, (int)(cbData / sizeof(char))).TrimEnd('\0');
                }
                finally
                {
                    NativeMemory.Free(pBuffer);
                }
            }

            return null;
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    /// <summary>
    /// Enumerates all environment variables in the specified scope.
    /// </summary>
    public static unsafe Collection<KeyValuePair<string, string>> EnumerateVariables(EnvironmentScope scope)
    {
        HKEY hKeyRoot = scope == EnvironmentScope.User ? HKEY.HKEY_CURRENT_USER : HKEY.HKEY_LOCAL_MACHINE;
        string subKey = scope == EnvironmentScope.User ? UserSubKey : SystemSubKey;

        using StringPtr lpSubKey = subKey;
        HKEY hKey = default;

        if (RegOpenKeyExW(hKeyRoot, lpSubKey.GetChars(), 0, KEY.KEY_READ, &hKey) != ERROR_SUCCESS)
            return new Collection<KeyValuePair<string, string>>();

        var results = new Collection<KeyValuePair<string, string>>();

        try
        {
            uint cValues = 0;
            uint maxNameLen = 0;
            uint maxValueLen = 0;

            if (RegQueryInfoKeyW(hKey, null, null, null, null, null, null, &cValues, &maxNameLen, &maxValueLen, null, null) != ERROR_SUCCESS)
                return results;

            maxNameLen++; // Null terminator
            uint dataCapacity = Math.Max(maxValueLen, (uint)sizeof(char));
            char* nameBuffer = null;
            byte* dataBuffer = null;

            try
            {
                nameBuffer = (char*)NativeMemory.Alloc(maxNameLen * sizeof(char));
                dataBuffer = (byte*)NativeMemory.Alloc(dataCapacity);

                for (uint i = 0; i < cValues; i++)
                {
                    uint nameLen = maxNameLen;
                    uint dataLen = dataCapacity;
                    uint type = 0;

                    var enumStatus = RegEnumValueW(hKey, i, nameBuffer, &nameLen, null, &type, dataBuffer, &dataLen);
                    if (enumStatus == ERROR_MORE_DATA && dataLen > dataCapacity)
                    {
                        NativeMemory.Free(dataBuffer);
                        dataBuffer = null;
                        dataCapacity = dataLen;
                        dataBuffer = (byte*)NativeMemory.Alloc(dataCapacity);
                        nameLen = maxNameLen;
                        enumStatus = RegEnumValueW(hKey, i, nameBuffer, &nameLen, null, &type, dataBuffer, &dataLen);
                    }

                    if (enumStatus == ERROR_SUCCESS && (type == REG.REG_SZ || type == REG.REG_EXPAND_SZ))
                    {
                        string name = new string(nameBuffer, 0, (int)nameLen);
                        string value = new string((char*)dataBuffer, 0, (int)(dataLen / sizeof(char))).TrimEnd('\0');
                        results.Add(new KeyValuePair<string, string>(name, value));
                    }
                }
            }
            finally
            {
                NativeMemory.Free(nameBuffer);
                NativeMemory.Free(dataBuffer);
            }
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }

        return results;
    }

    /// <summary>
    /// Sets or deletes a persistent environment variable and broadcasts the change.
    /// </summary>
    public static unsafe bool SetVariable(string name, string? value, EnvironmentScope scope)
    {
        HKEY hKeyRoot = scope == EnvironmentScope.User ? HKEY.HKEY_CURRENT_USER : HKEY.HKEY_LOCAL_MACHINE;
        string subKey = scope == EnvironmentScope.User ? UserSubKey : SystemSubKey;

        // Elevate privileges warning: Modifying System scope requires administrative access.
        uint samDesired = KEY.KEY_WRITE | KEY.KEY_READ;

        using StringPtr lpSubKey = subKey;
        using StringPtr lpValueName = name;

        HKEY hKey = default;

        int status = RegOpenKeyExW(hKeyRoot, lpSubKey.GetChars(), 0, samDesired, &hKey);
        if (status != ERROR_SUCCESS) return false;

        try
        {
            if (value == null)
            {
                // Deleting the environment variable
                status = RegDeleteValueW(hKey, lpValueName.GetChars());
                if (status is not ERROR_SUCCESS and not ERROR_FILE_NOT_FOUND)
                    return false;
            }
            else
            {
                // Preserve existing REG_EXPAND_SZ; for new/REG_SZ values only promote on paired %VAR% tokens.
                uint existingType = 0;
                uint existingSize = 0;
                bool preserveExpandSz =
                    RegQueryValueExW(hKey, lpValueName.GetChars(), null, &existingType, null, &existingSize) is ERROR_SUCCESS or ERROR_MORE_DATA &&
                    existingType == REG.REG_EXPAND_SZ;

                fixed (char* lpData = value)
                {
                    uint cbData = (uint)((value.Length + 1) * sizeof(char));

                    uint type = (preserveExpandSz || HasEnvironmentVariableReference(value))
                        ? REG.REG_EXPAND_SZ
                        : REG.REG_SZ;

                    status = RegSetValueExW(hKey, lpValueName.GetChars(), 0, type, (byte*)lpData, cbData);
                    if (status != ERROR_SUCCESS) return false;
                }
            }
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }

        // Inform the system of the global environment block updates
        NotifySystemEnvironmentChanged();
        return true;
    }

    private static bool HasEnvironmentVariableReference(string value)
    {
        var first = value.IndexOf('%', StringComparison.Ordinal);
        while (first >= 0 && first + 2 < value.Length)
        {
            var second = value.IndexOf('%', first + 1);
            if (second < 0)
                return false;

            if (second > first + 1)
            {
                var token = value.AsSpan(first + 1, second - first - 1);
                var valid = true;
                foreach (var c in token)
                {
                    if (char.IsWhiteSpace(c) || c == '=' || c == ';' || c == '\\' || c == '/')
                    {
                        valid = false;
                        break;
                    }
                }
                if (valid)
                    return true;
            }

            first = second;
        }

        return false;
    }

    /// <summary>
    /// Broadcasts a global message to all top-level windows notifying them of the change.
    /// </summary>
    private static unsafe void NotifySystemEnvironmentChanged()
    {
        // "Environment" string pointer required by WM_SETTINGCHANGE lParam
        string environmentParam = "Environment";

        using StringPtr lpEnv = environmentParam;

        // SendMessageTimeoutW blocks up to 5000ms per window hanging on it
        _ = SendMessageTimeoutW(
            HWND.HWND_BROADCAST,
            WM.WM_SETTINGCHANGE,
            0,
            (nint)lpEnv.GetVoid(),
            SMTO_ABORTIFHUNG,
            5000,
            null
        );
    }
}