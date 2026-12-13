// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.Win32;
using Rebound.Core.Native.Windows;
using Rebound.Core.Native.Wrappers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Core.SystemInformation.Software;

public static class UserInformation
{
    /// <summary>
    /// Checks if the current user is an admin or not.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if the user is an admin. Otherwise <see langword="false"/>.
    /// </returns>
    public static bool IsAdmin()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();

        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return true;

        using WindowsIdentity? linked = GetLinkedToken(identity);
        return linked != null && new WindowsPrincipal(linked).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static unsafe WindowsIdentity? GetLinkedToken(WindowsIdentity identity)
    {
        nint linkedToken = 0;
        try
        {
            uint returnLength = 0;
            if (!GetTokenInformation(
                    new((void*)identity.Token),
                    TOKEN_INFORMATION_CLASS.TokenLinkedToken,
                    &linkedToken,
                    (uint)sizeof(nint),
                    &returnLength) ||
                linkedToken == 0)
            {
                return null;
            }

            return new WindowsIdentity(linkedToken);
        }
        catch { return null; }
        finally
        {
            if (linkedToken != 0)
            {
                _ = CloseHandle(new((void*)linkedToken));
            }
        }
    }

    /// <summary>
    /// Gets the date and time the current user's password was last set.
    /// </summary>
    public static unsafe string GetPasswordLastSet()
    {
        using var userName = new StringPtr(Environment.UserName);
        USER_INFO_2* info = null;
        try
        {
            HRESULT hr = NetApi.NetUserGetInfo(null, userName.GetChars(), 2, (byte**)&info);
            if (FAILED(hr) || info == null) return "Never";

            long ticks = info->usri2_password_age;
            return DateTimeOffset.UtcNow
                .AddSeconds(-ticks)
                .ToLocalTime()
                .ToString("g", CultureInfo.CurrentCulture);
        }
        finally
        {
            if (info != null)
            {
                _ = NetApi.NetApiBufferFree(info);
            }
        }
    }

    /// <summary>
    /// Gets the date and time the current user's password will expire,
    /// or "Never" if it never expires.
    /// </summary>
    public static unsafe string GetPasswordExpiry()
    {
        const uint UF_DONT_EXPIRE_PASSWD = 0x10000;

        using var userName = new StringPtr(Environment.UserName);
        USER_INFO_2* info = null;
        USER_MODALS_INFO_0* modals = null;

        try
        {
            HRESULT hr = NetApi.NetUserGetInfo(null, userName.GetChars(), 2, (byte**)&info);
            if (FAILED(hr) || info == null) return "Never";

            uint passwordAge = info->usri2_password_age;
            if ((info->usri2_flags & UF_DONT_EXPIRE_PASSWD) != 0)
                return "Never";

            hr = NetApi.NetUserModalsGet(null, 0, (byte**)&modals);
            if (FAILED(hr) || modals == null) return "Never";

            uint maxPasswordAge = modals->usrmod0_max_passwd_age;
            if (maxPasswordAge == uint.MaxValue) return "Never";

            return DateTimeOffset.UtcNow
                .AddSeconds(-passwordAge)
                .AddSeconds(maxPasswordAge)
                .ToLocalTime()
                .ToString("g", CultureInfo.CurrentCulture);
        }
        finally
        {
            if (modals != null)
                _ = NetApi.NetApiBufferFree(modals);
            if (info != null)
                _ = NetApi.NetApiBufferFree(info);
        }
    }

    /// <summary>
    /// Checks if the current user is logged in with a Microsoft account for the entire user profile or not.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if the current user is tied to a Microsoft account. Otherwise <see langword="false"/>. 
    /// </returns>
    public static bool IsMicrosoftAccount()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var currentSid = identity.User?.Value;
        if (string.IsNullOrEmpty(currentSid)) return false;

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\IdentityStore\LogonCache");
        if (key == null) return false;

        foreach (var guid in key.GetSubKeyNames())
        {
            using var sidKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\IdentityStore\LogonCache\{guid}\Sid2Name\{currentSid}");
            var authority = sidKey?.GetValue("AuthenticatingAuthority") as string;
            if (authority?.Equals("MicrosoftAccount", StringComparison.OrdinalIgnoreCase) == true)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Retrieves the current user's folder.
    /// </summary>
    /// <returns>
    /// A <see langword="string"/> representing the full path to the current user's folder.
    /// </returns>
    public static string GetUserFolder()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>
    /// Retrieves the current user's desktop wallpaper path using the IDesktopWallpaper COM interface.
    /// </summary>
    /// <returns>
    /// A string corresponding to the wallpaper's full path on disk.
    /// </returns>
    public static string? GetWallpaperPath()
    {
        unsafe
        {
            using var clsid = new ObjectPtr<Guid>(CLSID.CLSID_DesktopWallpaper);
            using var iid = new ObjectPtr<Guid>(IID.IID_IDesktopWallpaper);
            using ComPtr<IDesktopWallpaper> desktopWallpaper = default;

            var hr = CoCreateInstance(
                clsid.Get(),
                null,
                (uint)CLSCTX.CLSCTX_LOCAL_SERVER,
                iid.Get(),
                (void**)desktopWallpaper.GetAddressOf());

            if (FAILED(hr)) return null;

            char* wallpaperPtr = null;
            hr = desktopWallpaper.Get()->GetWallpaper(null, &wallpaperPtr);

            if (FAILED(hr) || wallpaperPtr == null) return null;

            var wallpaperPath = new string(wallpaperPtr);
            CoTaskMemFree(wallpaperPtr);

            return string.IsNullOrEmpty(wallpaperPath) ? null : wallpaperPath;
        }
    }

    /// <summary>
    /// Retrieves the current user's profile picture path from the registry. It looks up the user's SID to find the corresponding registry key under
    /// "SOFTWARE\Microsoft\Windows\CurrentVersion\AccountPicture\Users\<SID>" and attempts to retrieve the path of the profile picture (preferring 
    /// higher resolution images if available).
    /// </summary>
    /// <returns>
    /// A string representing the file path to the user's profile picture. If the path cannot be found or an error occurs, it returns null.
    /// </returns>
    public static string GetUserPicturePath()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value;
            if (sid == null) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "User Account Pictures", "user.png");

            string regPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\AccountPicture\Users\{sid}";

            using var key = Registry.LocalMachine.OpenSubKey(regPath);
            if (key != null)
            {
                // Prefer the largest image available (Image1080 > Image192 > etc.)
                var imagePath = key.GetValue("Image1080") as string
                                ?? key.GetValue("Image192") as string
                                ?? key.GetValue("Image64") as string;

                if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
                {
                    return imagePath;
                }
            }
        }
        catch
        {

        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "User Account Pictures", "user.png");
    }

    /// <summary>
    /// Retrieves the current user's display name (full name) using the NetUserGetInfo API.
    /// </summary>
    /// <returns>
    /// A string representing the user's display name. If the API call fails or the full name is not set, it falls back to the username.
    /// </returns>
    public static unsafe string GetDisplayName()
    {
        try
        {
            HRESULT hr;
            using var userName = new StringPtr(Environment.UserName);
            byte* bufPtr = null;

            try
            {
                hr = NetApi.NetUserGetInfo(
                    null,
                    userName.GetChars(),
                    2,
                    &bufPtr);

                if (SUCCEEDED(hr) && bufPtr != null)
                {
                    var info = *(USER_INFO_2*)(nint)bufPtr;
                    string? fullName = info.usri2_full_name != null ? new string(info.usri2_full_name) : null;

                    if (!string.IsNullOrEmpty(fullName))
                    {
                        return fullName;
                    }
                }
            }
            finally
            {
                if (bufPtr != null)
                {
                    _ = NetApi.NetApiBufferFree(bufPtr);
                }
            }
        }
        catch
        {

        }

        // fallback: username if NetUserGetInfo fails
        return Environment.UserName;
    }
}
