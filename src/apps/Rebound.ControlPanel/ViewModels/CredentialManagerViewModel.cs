// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rebound.Core.Native.Wrappers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Security.Credentials;
using Windows.Security.Credentials.UI;
using Windows.Win32;
using Windows.Win32.Security.Credentials;
using Windows.Win32.UI.WindowsAndMessaging;
using WinUIEx;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.ControlPanel.ViewModels;

/// <summary>
/// Web credential (WinRT credential vault) wrapper class for data binding.
/// </summary>
internal partial class WebCredential : ObservableObject
{
    private readonly CredentialManagerViewModel _owner;

    public WebCredential(CredentialManagerViewModel owner)
    {
        _owner = owner;
    }

    [ObservableProperty] public partial string Url { get; set; } = string.Empty;

    [ObservableProperty] public partial string Username { get; set; } = string.Empty;

    [ObservableProperty] public partial string Password { get; set; } = string.Empty;

    [ObservableProperty] public partial bool IsPasswordAvailable { get; set; } = true;

    [ObservableProperty] public partial bool IsPasswordDisplayed { get; set; }

    public PasswordCredential? PasswordCredential { get; set; }

    /// <summary>
    /// Request user authentication and display the password if successful.
    /// </summary>
    [RelayCommand]
    public async Task ShowPasswordAsync()
    {
        if (!await _owner.AuthenticateUserAsync("Verify your identity to view the password."))
            return;

        if (PasswordCredential != null && string.IsNullOrEmpty(Password))
        {
            try
            {
                PasswordCredential.RetrievePassword();
                Password = PasswordCredential.Password;
            }
            catch
            {
                IsPasswordAvailable = false;
                return;
            }
        }

        IsPasswordDisplayed = true;
    }

    [RelayCommand]
    public async Task DeleteCredentialAsync()
    {
        var cd = new ContentDialog()
        {
            PrimaryButtonText = "Delete",
            XamlRoot = App.MainWindow?.Content.XamlRoot,
            Title = "Are you sure you want to delete this credential?",
            Content = $"This will delete the credential for {Url} with username {Username}. This action cannot be undone.",
            DefaultButton = ContentDialogButton.Primary,
            CloseButtonText = "Cancel"
        };

        var result = await cd.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            if (PasswordCredential != null)
                new PasswordVault().Remove(PasswordCredential);
            _owner.WebCredentials.Remove(this);
            _owner.RefreshDisplayedWebCredentials(_owner.WebCredentialSearchQuery);
        }
    }

    [RelayCommand]
    public async Task EditCredentialAsync()
    {
        if (!await _owner.AuthenticateUserAsync("Verify your identity to edit this credential."))
            return;

        string existingPassword = string.Empty;
        if (PasswordCredential != null)
        {
            try
            {
                PasswordCredential.RetrievePassword();
                existingPassword = PasswordCredential.Password;
            }
            catch { }
        }

        var cd = new ContentDialog()
        {
            PrimaryButtonText = "Save",
            XamlRoot = App.MainWindow?.Content.XamlRoot,
            Title = "Edit web credential",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "Cancel"
        };

        var sp = new StackPanel() { Spacing = 8 };

        var urlBox = new TextBox() { Header = "URL", Text = Url };
        var usernameBox = new TextBox() { Header = "Username", Text = Username };
        var passwordBox = new PasswordBox() { Header = "New Password (Optional)" };

        urlBox.TextChanged += UrlBox_TextChanged;
        usernameBox.TextChanged += UrlBox_TextChanged;
        passwordBox.PasswordChanged += PasswordBox_PasswordChanged;

        sp.Children.Add(urlBox);
        sp.Children.Add(usernameBox);
        sp.Children.Add(passwordBox);
        cd.Content = sp;

        ValidateInputFields();

        var result = await cd.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            string effectivePassword = string.IsNullOrEmpty(passwordBox.Password)
                ? existingPassword
                : passwordBox.Password;

            if (string.IsNullOrEmpty(effectivePassword))
                return;

            try
            {
                var vault = new PasswordVault();
                var oldCredential = PasswordCredential;
                var newCredential = new PasswordCredential(urlBox.Text, usernameBox.Text, effectivePassword);

                if (oldCredential?.Properties != null)
                {
                    foreach (var property in oldCredential.Properties)
                        newCredential.Properties.Add(property);
                }

                // Add before removing the old entry so a vault failure cannot delete the existing credential.
                vault.Add(newCredential);

                bool keyChanged =
                    !string.Equals(Url, urlBox.Text, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Username, usernameBox.Text, StringComparison.OrdinalIgnoreCase);

                if (keyChanged && oldCredential != null)
                {
                    try { vault.Remove(oldCredential); } catch { }
                }

                Url = urlBox.Text;
                Username = usernameBox.Text;
                Password = IsPasswordDisplayed ? effectivePassword : string.Empty;
                IsPasswordAvailable = true;
                PasswordCredential = newCredential;

                _owner.RefreshDisplayedWebCredentials(_owner.WebCredentialSearchQuery);
            }
            catch { }
        }

        void UrlBox_TextChanged(object sender, TextChangedEventArgs e) => ValidateInputFields();
        void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e) => ValidateInputFields();

        void ValidateInputFields()
            => cd.IsPrimaryButtonEnabled =
                !string.IsNullOrWhiteSpace(urlBox.Text) &&
                !string.IsNullOrWhiteSpace(usernameBox.Text) &&
                (!string.IsNullOrWhiteSpace(passwordBox.Password) || !string.IsNullOrEmpty(existingPassword));
    }
}

/// <summary>
/// Windows credential (Win32 credential vault) wrapper class for data binding.
/// </summary>
internal partial class WindowsCredential : ObservableObject
{
    private readonly CredentialManagerViewModel _owner;

    public WindowsCredential(CredentialManagerViewModel owner)
    {
        _owner = owner;
    }

    [ObservableProperty] public partial string Url { get; set; } = string.Empty;

    [ObservableProperty] public partial string? Username { get; set; } = string.Empty;

    [ObservableProperty] public partial string Name { get; set; } = string.Empty;

    [ObservableProperty] public partial string LastWritten { get; set; } = string.Empty;

    [ObservableProperty] public partial bool Persist { get; set; }

    [ObservableProperty] public partial CRED_TYPE Type { get; set; }

    [ObservableProperty] public partial string Password { get; set; } = string.Empty;

    [ObservableProperty] public partial bool IsPasswordAvailable { get; set; } = true;

    [ObservableProperty] public partial bool IsPasswordDisplayed { get; set; }

    [RelayCommand]
    public async Task ShowPasswordAsync()
    {
        if (!await _owner.AuthenticateUserAsync("Verify your identity to view the password."))
            return;

        if (string.IsNullOrEmpty(Password))
        {
            if (!TryReadPassword(out var pwd))
            {
                IsPasswordAvailable = false;
                return;
            }
            Password = pwd;
        }

        IsPasswordDisplayed = true;
    }

    private unsafe bool TryReadPassword(out string password)
    {
        password = string.Empty;

        if (!PInvoke.CredRead(Name, Type, out var credential))
            return false;

        using (credential)
        {
            CREDENTIALW* p = (CREDENTIALW*)credential.DangerousGetHandle();
            if (p == null || p->CredentialBlob == null || p->CredentialBlobSize == 0)
                return false;

            int byteCount = checked((int)p->CredentialBlobSize);
            if (byteCount % sizeof(char) != 0)
                return false;

            password = new string((char*)p->CredentialBlob, 0, byteCount / sizeof(char));
            return true;
        }
    }

    [RelayCommand]
    public async Task DeleteCredentialAsync()
    {
        var cd = new ContentDialog()
        {
            PrimaryButtonText = "Delete",
            XamlRoot = App.MainWindow?.Content.XamlRoot,
            Title = "Are you sure you want to delete this credential?",
            Content = $"This will delete the credential for {Url} with username {Username}. This action cannot be undone.",
            DefaultButton = ContentDialogButton.Primary,
            CloseButtonText = "Cancel"
        };

        var result = await cd.ShowAsync();
        if (result == ContentDialogResult.Primary)
            DeleteCredential();
    }

    private void DeleteCredential()
    {
        PInvoke.CredDelete(Name, Type);
        _owner.WindowsCredentials.Remove(this);
        _owner.RefreshDisplayedWindowsCredentials(_owner.WindowsCredentialSearchQuery);
    }

    [RelayCommand]
    public async Task EditCredentialAsync()
    {
        var cd = new ContentDialog()
        {
            PrimaryButtonText = "Save",
            XamlRoot = App.MainWindow?.Content.XamlRoot,
            Title = "Edit Windows Credential",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "Cancel"
        };

        var sp = new StackPanel() { Spacing = 8 };

        var targetNameBox = new TextBox() { Header = "Target Name", Text = Name };
        var usernameBox = new TextBox() { Header = "Username", Text = Username };
        var passwordBox = new PasswordBox() { Header = "New Password (Optional)" };

        targetNameBox.TextChanged += InputChanged;
        usernameBox.TextChanged += InputChanged;
        passwordBox.PasswordChanged += PasswordChanged;

        sp.Children.Add(targetNameBox);
        sp.Children.Add(usernameBox);
        sp.Children.Add(passwordBox);
        cd.Content = sp;

        ValidateInputFields();

        var result = await cd.ShowAsync();
        if (result == ContentDialogResult.Primary)
            UpdateWindowsCredential(targetNameBox.Text, usernameBox.Text, passwordBox.Password);

        void InputChanged(object sender, TextChangedEventArgs e) => ValidateInputFields();
        void PasswordChanged(object sender, RoutedEventArgs e) => ValidateInputFields();

        void ValidateInputFields()
        {
            bool targetChanged = !string.Equals(Name, targetNameBox.Text, StringComparison.OrdinalIgnoreCase);
            bool requiresPassword = targetChanged && !IsPasswordAvailable;
            passwordBox.Header = requiresPassword ? "New Password (Required)" : "New Password (Optional)";
            cd.IsPrimaryButtonEnabled =
                !string.IsNullOrWhiteSpace(targetNameBox.Text) &&
                !string.IsNullOrWhiteSpace(usernameBox.Text) &&
                (!requiresPassword || !string.IsNullOrEmpty(passwordBox.Password));
        }
    }

    private unsafe void UpdateWindowsCredential(string newTargetName, string? newUsername, string newPassword)
    {
        if (!PInvoke.CredRead(Name, Type, out var credential))
            return;

        using (credential)
        {
            CREDENTIALW* existing = (CREDENTIALW*)credential.DangerousGetHandle();
            if (existing == null)
                return;

            using StringPtr targetNamePtr = newTargetName;
            using StringPtr usernamePtr = newUsername ?? string.Empty;
            using StringPtr passwordPtr = newPassword;

            bool sameTarget = string.Equals(Name, newTargetName, StringComparison.OrdinalIgnoreCase);
            uint writeFlags = 0u;

            // Start from the existing struct to preserve Type, Persist (including Enterprise), Comment, TargetAlias, Attributes, and existing password blob.
            CREDENTIALW updatedCredential = *existing;
            updatedCredential.TargetName = new(targetNamePtr.GetChars());
            updatedCredential.UserName = new(usernamePtr.GetChars());

            if (!string.IsNullOrEmpty(newPassword))
            {
                updatedCredential.CredentialBlob = (byte*)passwordPtr.GetChars();
                updatedCredential.CredentialBlobSize = (uint)(newPassword.Length * sizeof(char));
            }
            else if (existing->CredentialBlobSize == 0)
            {
                if (!sameTarget)
                    return;

                // CRED_PRESERVE_CREDENTIAL_BLOB preserves an unreadable LSASS secret when updating in place.
                writeFlags = 1u;
            }

            if (PInvoke.CredWrite(in updatedCredential, writeFlags))
            {
                if (!sameTarget)
                    PInvoke.CredDelete(Name, Type);

                Url = CredentialManagerViewModel.ExtractTargetWithRegex(newTargetName);
                Username = newUsername;
                Name = newTargetName;
                if (!string.IsNullOrEmpty(newPassword))
                {
                    IsPasswordAvailable = true;
                    if (IsPasswordDisplayed)
                        Password = newPassword;
                }
                LastWritten = DateTime.Now.ToString((IFormatProvider?)null);

                _owner.RefreshDisplayedWindowsCredentials(
                    _owner.WindowsCredentialSearchQuery);
            }
        }
    }
}

internal partial class CredentialManagerViewModel : ObservableObject
{
    public ObservableCollection<WebCredential> DisplayedWebCredentials { get; } = [];
    public List<WebCredential> WebCredentials { get; set; } = [];

    [ObservableProperty] public partial string WebCredentialSearchQuery { get; set; } = string.Empty;

    public ObservableCollection<WindowsCredential> DisplayedWindowsCredentials { get; } = [];
    public List<WindowsCredential> WindowsCredentials { get; set; } = [];

    [ObservableProperty] public partial string WindowsCredentialSearchQuery { get; set; } = string.Empty;

    public bool IsAuthenticated { get; set; }

    public async Task<bool> AuthenticateUserAsync(string prompt)
    {
        if (IsAuthenticated)
            return true;

        try
        {
            var availability = await UserConsentVerifier.CheckAvailabilityAsync();
            if (availability != UserConsentVerifierAvailability.Available)
            {
                if (App.MainWindow?.Content?.XamlRoot is { } xamlRoot)
                {
                    var dialog = new ContentDialog
                    {
                        Title = "Verification unavailable",
                        Content = "Windows Hello or device sign-in verification is not configured on this PC, so stored passwords cannot be revealed.",
                        CloseButtonText = "OK",
                        XamlRoot = xamlRoot
                    };
                    await dialog.ShowAsync();
                }

                return false;
            }

            var result = await UserConsentVerifier.RequestVerificationAsync(prompt);
            if (result != UserConsentVerificationResult.Verified)
                return false;

            IsAuthenticated = true;

            if (App.MainWindow != null)
            {
                unsafe
                {
                    PInvoke.SetWindowDisplayAffinity(
                        new((void*)App.MainWindow.GetWindowHandle()),
                        WINDOW_DISPLAY_AFFINITY.WDA_MONITOR);
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ClearSecrets()
    {
        IsAuthenticated = false;

        foreach (var cred in WebCredentials)
        {
            cred.Password = string.Empty;
            cred.IsPasswordDisplayed = false;
        }

        foreach (var cred in WindowsCredentials)
        {
            cred.Password = string.Empty;
            cred.IsPasswordDisplayed = false;
        }
    }

    public void ReloadState()
    {
        IsAuthenticated = false;
        WebCredentialSearchQuery = string.Empty;
        WindowsCredentialSearchQuery = string.Empty;

        DisplayedWebCredentials.Clear();
        DisplayedWindowsCredentials.Clear();

        var webCredentials = GetWebCredentials();
        WebCredentials = webCredentials;
        foreach (var cred in webCredentials)
            DisplayedWebCredentials.Add(cred);

        var windowsCredentials = GetWindowsCredentials();
        WindowsCredentials = windowsCredentials;
        foreach (var cred in windowsCredentials)
            DisplayedWindowsCredentials.Add(cred);

        RefreshDisplayedWebCredentials(string.Empty);
        RefreshDisplayedWindowsCredentials(string.Empty);
    }

    partial void OnWebCredentialSearchQueryChanged(string value)
        => RefreshDisplayedWebCredentials(value);

    partial void OnWindowsCredentialSearchQueryChanged(string value)
        => RefreshDisplayedWindowsCredentials(value);

    public void RefreshDisplayedWebCredentials(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            DisplayedWebCredentials.Clear();
            foreach (var cred in WebCredentials)
                DisplayedWebCredentials.Add(cred);
        }
        else
        {
            var filtered = WebCredentials.FindAll(c => c.Url.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Username.Contains(query, StringComparison.OrdinalIgnoreCase));
            DisplayedWebCredentials.Clear();
            foreach (var cred in filtered)
                DisplayedWebCredentials.Add(cred);
        }
    }

    public void RefreshDisplayedWindowsCredentials(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            DisplayedWindowsCredentials.Clear();
            foreach (var cred in WindowsCredentials)
                DisplayedWindowsCredentials.Add(cred);
        }
        else
        {
            var filtered = WindowsCredentials.FindAll(c => c.Url.Contains(query, StringComparison.OrdinalIgnoreCase) || (c.Username?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
            DisplayedWindowsCredentials.Clear();
            foreach (var cred in filtered)
                DisplayedWindowsCredentials.Add(cred);
        }
    }

    [RelayCommand]
    public async Task AddWebCredentialAsync()
    {
        var cd = new ContentDialog()
        {
            PrimaryButtonText = "Add",
            XamlRoot = App.MainWindow?.Content.XamlRoot,
            Title = "Add web credential",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "Cancel"
        };

        var sp = new StackPanel() { Spacing = 8 };

        var urlBox = new TextBox() { Header = "URL" };
        var usernameBox = new TextBox() { Header = "Username" };
        var passwordBox = new PasswordBox() { Header = "Password" };

        urlBox.TextChanged += UrlBox_TextChanged;
        usernameBox.TextChanged += UrlBox_TextChanged;
        passwordBox.PasswordChanged += PasswordBox_PasswordChanged;

        sp.Children.Add(urlBox);
        sp.Children.Add(usernameBox);
        sp.Children.Add(passwordBox);
        cd.Content = sp;

        var result = await cd.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            var vault = new PasswordVault();
            var credential = new PasswordCredential(urlBox.Text, usernameBox.Text, passwordBox.Password);
            vault.Add(credential);

            var newCred = new WebCredential(this)
            {
                Url = urlBox.Text,
                Username = usernameBox.Text,
                Password = string.Empty,
                IsPasswordAvailable = true,
                PasswordCredential = credential
            };

            WebCredentials.Add(newCred);
            RefreshDisplayedWebCredentials(WebCredentialSearchQuery);
        }

        void UrlBox_TextChanged(object sender, TextChangedEventArgs e) => ValidateInputFields();
        void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e) => ValidateInputFields();

        void ValidateInputFields()
            => cd.IsPrimaryButtonEnabled =
                !string.IsNullOrWhiteSpace(urlBox.Text) &&
                !string.IsNullOrWhiteSpace(usernameBox.Text) &&
                !string.IsNullOrWhiteSpace(passwordBox.Password);
    }

    [RelayCommand]
    public async Task AddWindowsCredentialAsync()
    {
        var cd = new ContentDialog()
        {
            PrimaryButtonText = "Add",
            XamlRoot = App.MainWindow?.Content.XamlRoot,
            Title = "Add Windows Credential",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "Cancel"
        };

        var sp = new StackPanel() { Spacing = 8 };

        var targetNameBox = new TextBox() { Header = "Target Name" };
        var usernameBox = new TextBox() { Header = "Username" };
        var passwordBox = new PasswordBox() { Header = "Password" };

        targetNameBox.TextChanged += InputChanged;
        usernameBox.TextChanged += InputChanged;
        passwordBox.PasswordChanged += PasswordChanged;

        sp.Children.Add(targetNameBox);
        sp.Children.Add(usernameBox);
        sp.Children.Add(passwordBox);
        cd.Content = sp;

        var result = await cd.ShowAsync();
        if (result == ContentDialogResult.Primary)
            AddWindowsCredential(targetNameBox.Text, usernameBox.Text, passwordBox.Password);

        void InputChanged(object sender, TextChangedEventArgs e) => ValidateInputFields();
        void PasswordChanged(object sender, RoutedEventArgs e) => ValidateInputFields();

        void ValidateInputFields()
            => cd.IsPrimaryButtonEnabled =
                !string.IsNullOrWhiteSpace(targetNameBox.Text) &&
                !string.IsNullOrWhiteSpace(usernameBox.Text) &&
                !string.IsNullOrWhiteSpace(passwordBox.Password);
    }

    private unsafe void AddWindowsCredential(string targetName, string username, string password)
    {
        using StringPtr targetNamePtr = targetName;
        using StringPtr usernamePtr = username;
        using StringPtr passwordPtr = password;

        CREDENTIALW cred = new CREDENTIALW()
        {
            Type = CRED_TYPE.CRED_TYPE_GENERIC,
            TargetName = new(targetNamePtr.GetChars()),
            UserName = new(usernamePtr.GetChars()),
            CredentialBlob = (byte*)passwordPtr.GetChars(),
            CredentialBlobSize = (uint)(password.Length * sizeof(char)),
            Persist = CRED_PERSIST.CRED_PERSIST_LOCAL_MACHINE,
        };

        if (PInvoke.CredWrite(&cred, 0))
        {
            WindowsCredentials.Add(new WindowsCredential(this)
            {
                Name = targetName,
                Url = ExtractTargetWithRegex(targetName),
                Username = username,
                Password = string.Empty,
                IsPasswordAvailable = !string.IsNullOrEmpty(password),
                Type = cred.Type,
                Persist = true,
                LastWritten = DateTime.Now.ToString((IFormatProvider?)null)
            });

            RefreshDisplayedWindowsCredentials(WindowsCredentialSearchQuery);
        }
    }

    public List<WebCredential> GetWebCredentials()
    {
        var credentialsList = new List<WebCredential>();

        try
        {
            var credentialList = new PasswordVault().RetrieveAll();

            foreach (var cred in credentialList)
            {
                var credItem = new WebCredential(this)
                {
                    Url = cred.Resource,
                    Username = cred.UserName,
                    Password = string.Empty,
                    IsPasswordAvailable = true,
                    PasswordCredential = cred
                };
                credentialsList.Add(credItem);
            }
        }
        catch
        {
        }

        return credentialsList;
    }

    public unsafe List<WindowsCredential> GetWindowsCredentials()
    {
        if (!PInvoke.CredEnumerate(null, out uint count, out var creds))
            return [];

        using (creds)
        {
            var list = new List<WindowsCredential>((int)count);

            CREDENTIALW** credentialArray =
                (CREDENTIALW**)creds.DangerousGetHandle();

            for (int i = 0; i < count; i++)
            {
                CREDENTIALW* p = credentialArray[i];

                if (p == null)
                    continue;

                CREDENTIALW c = *p;

                bool isPasswordAvailable =
                    c.CredentialBlob != null &&
                    c.CredentialBlobSize > 0 &&
                    c.CredentialBlobSize % sizeof(char) == 0;

                string targetName = c.TargetName.ToString();

                list.Add(new WindowsCredential(this)
                {
                    Url = ExtractTargetWithRegex(targetName),
                    Username = c.UserName.ToString(),
                    Persist = c.Persist != CRED_PERSIST.CRED_PERSIST_NONE,
                    LastWritten =
                        c.LastWritten.dwHighDateTime == 0 &&
                        c.LastWritten.dwLowDateTime == 0
                            ? string.Empty
                            : TryGetFileTime(c.LastWritten),
                    Type = c.Type,
                    Name = targetName,
                    Password = string.Empty,
                    IsPasswordAvailable = isPasswordAvailable
                });
            }

            return list;
        }
    }

    public static string ExtractTargetWithRegex(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        return TargetCleanupRegex().Replace(input, string.Empty);
    }

    private static string TryGetFileTime(global::System.Runtime.InteropServices.ComTypes.FILETIME ft)
    {
        try
        {
            long fileTime = ((long)ft.dwHighDateTime << 32) | (ft.dwLowDateTime & 0xFFFFFFFFL);
            if (fileTime <= 0) return string.Empty;
            return DateTime.FromFileTime(fileTime).ToString((IFormatProvider?)null);
        }
        catch
        {
            return string.Empty;
        }
    }

    [GeneratedRegex(@"^[^:]+:[^=]+=")]
    private static partial Regex TargetCleanupRegex();
}