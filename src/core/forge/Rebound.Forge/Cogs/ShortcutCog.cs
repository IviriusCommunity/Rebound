// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core;
using Rebound.Core.Native.Wrappers;
using Rebound.Core.Settings;
using Rebound.Core.Storage;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Forge.Cogs;

/// <summary>
/// Creates a shortcut to an executable inside the start menu in the Rebound folder.
/// </summary>
public class ShortcutCog : ICog
{
    /// <inheritdoc/>
    public required string CogName { get; set; }

    /// <inheritdoc/>
    public required Guid CogId { get; set; }

    /// <inheritdoc/>
    public required bool RequiresElevation { get; set; }

    /// <inheritdoc/>
    public string CogDescription { get => $"Create shortcut '{ShortcutName}' for executable '{ExePath}'."; }

    /// <summary>
    /// Path of the target executable to be launched.
    /// </summary>
    public required string ExePath { get; set; }

    /// <summary>
    /// The display name of the shortcut.
    /// </summary>
    public required string ShortcutName { get; set; }

    /// <summary>
    /// Location of the icon to be used. Leave empty to use the target executable's icon.
    /// </summary>
    public string? IconLocation { get; set; }

    /// <summary>
    /// Returns the full path to a Start Menu shortcut with the specified name.
    /// </summary>
    public static string GetShortcutPath(string shortcutName)
    {
        if (string.IsNullOrWhiteSpace(shortcutName) ||
            shortcutName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            shortcutName.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid shortcut name.", nameof(shortcutName));
        }

        string baseDir = Path.GetFullPath(Variables.ReboundStartMenuFolder);
        string fullPath = Path.GetFullPath(Path.Combine(baseDir, $"{shortcutName}.lnk"));
        string prefix = baseDir.EndsWith(Path.DirectorySeparatorChar)
            ? baseDir
            : baseDir + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Shortcut path escapes the Start Menu folder.", nameof(shortcutName));

        return fullPath;
    }

    /// <inheritdoc/>
    public unsafe Task<CogOperationResult> ApplyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!SettingsManager.GetValue("InstallShortcuts", "rebound", true))
                return Task.FromResult(new CogOperationResult(true, null, true, true));

            var shortcutPath = GetShortcutPath(ShortcutName);

            DirectoryEx.Create(Variables.ReboundStartMenuFolder);

            // Create IShellLink instance
            using ComPtr<IShellLinkW> shellLink = default;
            using ObjectPtr<Guid> iid = IID.IID_IShellLinkW;
            using ObjectPtr<Guid> clsid = CLSID.CLSID_ShellLink;

            var hr = CoCreateInstance(
                clsid.Get(),
                null,
                (uint)CLSCTX.CLSCTX_INPROC_SERVER,
                iid.Get(),
                (void**)shellLink.GetAddressOf());

            if (hr.FAILED || shellLink.Get() is null)
            {
                ReboundLogger.WriteToLog(
                    "ShortcutCog Apply",
                    $"CoCreateInstance failed. HRESULT=0x{hr.Value:X}, pointer null? {shellLink.Get() is null}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "COM_EXCEPTION", false));
            }

            // Set executable path
            using StringPtr exePath = ExePath;
            hr = shellLink.Get()->SetPath(exePath.GetChars());
            if (hr.FAILED)
                return Task.FromResult(new CogOperationResult(false, "COM_SET_PATH_FAILED", false));

            // Set working directory
            var workingDirectory = Path.GetDirectoryName(ExePath);
            if (!string.IsNullOrEmpty(workingDirectory))
            {
                using StringPtr workingDir = workingDirectory;
                shellLink.Get()->SetWorkingDirectory(workingDir.GetChars());
            }

            // Set icon if provided
            if (!string.IsNullOrEmpty(IconLocation))
            {
                using StringPtr iconLocation = IconLocation;
                shellLink.Get()->SetIconLocation(iconLocation.GetChars(), 0);
            }

            // Query IPersistFile and save
            using ComPtr<IPersistFile> persistFile = default;
            using ObjectPtr<Guid> iid2 = IID.IID_IPersistFile;

            hr = ((IUnknown*)shellLink.Get())->QueryInterface(iid2.Get(), (void**)persistFile.GetAddressOf());

            if (hr.FAILED || persistFile.Get() is null)
            {
                ReboundLogger.WriteToLog(
                    "ShortcutCog Apply",
                    $"QueryInterface(IPersistFile) failed. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "COM_EXCEPTION", false));
            }

            using StringPtr shortcutPathPtr = shortcutPath;
            hr = persistFile.Get()->Save(shortcutPathPtr.GetChars(), true);
            if (hr.FAILED)
            {
                ReboundLogger.WriteToLog(
                    "ShortcutCog Apply",
                    $"IPersistFile.Save failed. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "COM_SAVE_FAILED", false));
            }

            return Task.FromResult(new CogOperationResult(true, null, true));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "ShortcutCog Apply",
                "An exception occurred while applying the shortcut cog.",
                LogMessageSeverity.Error,
                ex);
            return Task.FromResult(new CogOperationResult(false, "EXCEPTION", false));
        }
    }

    /// <inheritdoc/>
    public Task<CogOperationResult> RemoveAsync(CancellationToken cancellationToken)
    {
        try
        {
            var shortcutPath = GetShortcutPath(ShortcutName);

            if (File.Exists(shortcutPath))
                File.Delete(shortcutPath);

            return Task.FromResult(new CogOperationResult(true, null, true));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "ShortcutCog Remove",
                "An exception occurred while removing the shortcut cog.",
                LogMessageSeverity.Error,
                ex);
            return Task.FromResult(new CogOperationResult(false, "EXCEPTION", false));
        }
    }

    /// <inheritdoc/>
    public Task<CogStatus> GetStatusAsync()
    {
        try
        {
            if (!SettingsManager.GetValue("InstallShortcuts", "rebound", true))
                return Task.FromResult(new CogStatus(CogState.Ignorable, "Shortcuts are disabled."));

            return Task.FromResult(new CogStatus(File.Exists(GetShortcutPath(ShortcutName)) ? CogState.Installed : CogState.NotInstalled));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "ShortcutCog GetStatus",
                "An exception occurred while checking the shortcut cog.",
                LogMessageSeverity.Error,
                ex);
            return Task.FromResult(new CogStatus(CogState.Unknown, "Failed to get status."));
        }
    }
}