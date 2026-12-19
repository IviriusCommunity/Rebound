// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.WinUI;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Rebound.Cleanup.Helpers;
using Rebound.Cleanup.Items;
using Rebound.Core.Environment;
using Rebound.Core.Native.Wrappers;
using Rebound.Core.Settings;
using Rebound.Core.SystemInformation.Software;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Windows.Foundation;
using Windows.System;
using Windows.UI.Shell;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

using WinUIEx;

namespace Rebound.Cleanup.ViewModels;

internal partial class MainViewModel : ObservableObject
{
    public ObservableCollection<DriveComboBoxItem> DriveItems { get; } = DriveHelper.GetDriveItems();

    public ObservableCollection<CleanItem> CleanItems { get; set; } = [];

    public bool IsRunningAsAdmin { get; } = ApplicationEnvironment.IsRunningAsAdmin();

    [ObservableProperty] public partial int FilesCount { get; set; }

    [ObservableProperty] public partial long FilesSize { get; set; } = 0;

    [ObservableProperty] public partial int SelectedFilesCount { get; set; }

    [ObservableProperty] public partial long SelectedFilesSize { get; set; } = 0;

    [ObservableProperty] public partial bool IsLoading { get; set; } = false;

    [ObservableProperty] public partial bool? IsEverythingSelected { get; set; }

    [ObservableProperty] public partial bool CanItemsBeClicked { get; set; } = true;

    [ObservableProperty] public partial int SelectedDriveIndex { get; set; }

    [ObservableProperty] public partial int MaxProgress { get; set; }

    [ObservableProperty] public partial int CurrentProgress { get; set; }

    [ObservableProperty] public partial string CurrentTask { get; set; }

    [ObservableProperty] public partial string CurrentOperation { get; set; }

    [ObservableProperty] public partial bool CompactLayout { get; set; }

    [ObservableProperty] public partial bool EnableLegacyLaunch { get; set; } = true;

    partial void OnIsEverythingSelectedChanged(bool? oldValue, bool? newValue)
    {
        switch (newValue)
        {
            case true:
                foreach (var item in CleanItems)
                {
                    item.IsChecked = true;
                }
                break;
            case false:
                foreach (var item in CleanItems)
                {
                    item.IsChecked = false;
                }
                break;
        }
    }

    private bool _isInitializing;

    async partial void OnSelectedDriveIndexChanged(int oldValue, int newValue)
    {
        if (_isInitializing || newValue < 0 || newValue >= DriveItems.Count)
            return;

        SettingsManager.SetValue("SelectedDriveIndex", "cleanmgr", newValue);
        await RefreshCleanupListAsync(DriveItems[newValue]).ConfigureAwait(true);
    }

    public readonly SettingsListener _listener;

    public MainViewModel()
    {
        _isInitializing = true;
        try
        {
            var savedIndex = SettingsManager.GetValue("SelectedDriveIndex", "cleanmgr", 0);
            var initialDriveRoot = App.InitialDriveRoot;
            App.InitialDriveRoot = null;

            var targetIndex = FindDriveIndex(initialDriveRoot);
            SelectedDriveIndex = DriveItems.Count > 0
                ? (targetIndex >= 0 ? targetIndex : Math.Clamp(savedIndex, 0, DriveItems.Count - 1))
                : -1;
        }
        finally
        {
            _isInitializing = false;
        }
        _listener = new SettingsListener();
    }

    public int FindDriveIndex(string? driveRoot)
    {
        if (string.IsNullOrWhiteSpace(driveRoot))
            return -1;

        var normalized = driveRoot.Trim();
        for (var i = 0; i < DriveItems.Count; i++)
        {
            var path = DriveItems[i].DrivePath;
            if (!string.IsNullOrEmpty(path) &&
                (path.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                 path.StartsWith(normalized[..Math.Min(2, normalized.Length)], StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        return -1;
    }

    public void UpdateSettings()
    {
        EnableLegacyLaunch = SettingsManager.GetValue("EnableLegacyLaunch", "rebound", true);
    }

    [RelayCommand]
    public static void DeleteOldRestorePointsAndShadowCopies()
    {
        try
        {
            var systemDriveRoot = Path.GetPathRoot(Environment.SystemDirectory);
            if (string.IsNullOrEmpty(systemDriveRoot) || systemDriveRoot.Length < 2)
                return;

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "vssadmin.exe",
                Arguments = $"delete shadows /for={systemDriveRoot[..2]} /oldest /quiet",
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch (Win32Exception)
        {
        }
        catch
        {
        }
    }

    [RelayCommand]
    public static void LaunchDefrag()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "dfrgui.exe",
                UseShellExecute = true
            });
        }
        catch (Win32Exception)
        {
        }
    }

    private CancellationTokenSource _globalIndexingCancellationToken = new();

    [RelayCommand]
    public async Task RefreshCleanupListAsync(DriveComboBoxItem selectedItem)
    {
        if (selectedItem == null)
            return;

        // Swap in a fresh CTS and cancel/dispose the previous one cleanly
        var previousCts = _globalIndexingCancellationToken;
        var currentCts = new CancellationTokenSource();
        _globalIndexingCancellationToken = currentCts;
        var token = currentCts.Token;

        try
        {
            await previousCts.CancelAsync().ConfigureAwait(true);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            previousCts.Dispose();
        }

        if (token.IsCancellationRequested)
            return;

        // Reset the list and properties to default
        CleanItems.Clear();
        FilesSize = 0;
        FilesCount = 0;
        SelectedFilesSize = 0;
        SelectedFilesCount = 0;
        CurrentProgress = 0;

        // Store everything on the main thread
        var discoveredItems = new List<CleanItem>();

        // Capture these here for thread safety just in case
        var systemDriveRoot = Path.GetPathRoot(Environment.SystemDirectory);
        var isSystemDrive = !string.IsNullOrEmpty(systemDriveRoot)
            && string.Equals(selectedItem.DrivePath, systemDriveRoot, StringComparison.OrdinalIgnoreCase);
        var isRunningAsAdmin = IsRunningAsAdmin;

        // Offload all heavy I/O stuff to a background thread
        try
        {
        await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            // Helper to instantiate and refresh items on the background thread
            async Task AddItem(
                string name,
                CleanTarget[] targets,
                string image,
                string description,
                string id,
                string targetLaunchPath,
                bool isChecked = false)
            {
                var item = new CleanItem(isChecked)
                {
                    Name = name,
                    CleanTargets = targets,
                    Description = description,
                    ImagePath = image,
                    ItemID = id,
                    LaunchTargetPath = targetLaunchPath
                };
                lock (discoveredItems)
                {
                    discoveredItems.Add(item);
                }
            }

            // ---------------
            // Any disk, admin
            // ---------------
            if (isRunningAsAdmin)
            {
                // -----------
                // Recycle Bin
                // -----------
                await AddItem(
                    "Recycle Bin (All Users)",
                    [new CleanTarget()
                    {
                        Path = Path.Combine(selectedItem.DrivePath, "$Recycle.Bin"),

                        // Custom deletion action for Admin mode
                        CustomDeleteAction = async (target, progressReporter, cancellationToken) =>
                        {
                            await Task.Run(() =>
                            {
                                var recycleBinRootPath = Path.Combine(
                                    selectedItem.DrivePath,
                                    "$Recycle.Bin");

                                if (!Directory.Exists(recycleBinRootPath))
                                    return;

                                try
                                {
                                    if ((File.GetAttributes(recycleBinRootPath) & FileAttributes.ReparsePoint) != 0)
                                        return;
                                }
                                catch { return; }

                                long batchSize = 0;
                                int batchCount = 0;
                                string lastReportedFilePath = string.Empty;

                                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                                var failures = new List<Exception>();

                                var options = new EnumerationOptions
                                {
                                    RecurseSubdirectories = false,
                                    IgnoreInaccessible = false,
                                    AttributesToSkip = 0
                                };

                                foreach (string sidPath in Directory.EnumerateDirectories(recycleBinRootPath))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();

                                    try
                                    {
                                        if ((File.GetAttributes(sidPath) & FileAttributes.ReparsePoint) != 0)
                                            continue;
                                    }
                                    catch { continue; }

                                    var blockedDirectories = new HashSet<string>(
                                        StringComparer.OrdinalIgnoreCase);

                                    var stack = new Stack<(string Path, bool Expanded)>();

                                    // Enumerate children of $Recycle.Bin\<SID> so the SID folder itself and its desktop.ini are preserved
                                    try
                                    {
                                        foreach (string child in Directory.EnumerateFileSystemEntries(sidPath, "*", options))
                                        {
                                            if (Path.GetFileName(child).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                                                continue;

                                            stack.Push((child, false));
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        failures.Add(ex);
                                        continue;
                                    }

                                    while (stack.Count > 0)
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();

                                        var (path, expanded) = stack.Pop();

                                        FileAttributes attributes;

                                        try
                                        {
                                            attributes = File.GetAttributes(path);
                                        }
                                        catch (FileNotFoundException) { continue; }
                                        catch (DirectoryNotFoundException) { continue; }
                                        catch (Exception ex)
                                        {
                                            failures.Add(ex);
                                            continue;
                                        }

                                        bool isDirectory =
                                            (attributes & FileAttributes.Directory) != 0;

                                        bool isReparsePoint =
                                            (attributes & FileAttributes.ReparsePoint) != 0;

                                        try
                                        {
                                            // Never traverse a reparse point.
                                            // Delete the link itself instead.
                                            if (isReparsePoint)
                                            {
                                                if (isDirectory)
                                                    Directory.Delete(path, false);
                                                else
                                                    File.Delete(path);

                                                continue;
                                            }

                                            if (isDirectory)
                                            {
                                                if (!expanded)
                                                {
                                                    stack.Push((path, true));

                                                    try
                                                    {
                                                        foreach (string child in
                                                            Directory.EnumerateFileSystemEntries(
                                                                path, "*", options))
                                                        {
                                                            stack.Push((child, false));
                                                        }
                                                    }
                                                    catch (FileNotFoundException) { }
                                                    catch (DirectoryNotFoundException) { }
                                                    catch (Exception ex)
                                                    {
                                                        blockedDirectories.Add(path);
                                                        failures.Add(ex);
                                                    }

                                                    continue;
                                                }

                                                // Don't remove a directory whose contents
                                                // couldn't be completely enumerated.
                                                if (blockedDirectories.Contains(path))
                                                    continue;

                                                // Remove hidden, system and read-only flags.
                                                File.SetAttributes(
                                                    path,
                                                    attributes & ~(
                                                        FileAttributes.Hidden |
                                                        FileAttributes.System |
                                                        FileAttributes.ReadOnly));

                                                // Post-order deletion: contents are already gone.
                                                Directory.Delete(path, false);
                                            }
                                            else
                                            {
                                                long fileSize = 0;

                                                try
                                                {
                                                    fileSize = new FileInfo(path).Length;
                                                }
                                                catch (FileNotFoundException) { }
                                                catch (IOException) { }

                                                File.SetAttributes(
                                                    path,
                                                    attributes & ~(
                                                        FileAttributes.Hidden |
                                                        FileAttributes.System |
                                                        FileAttributes.ReadOnly));

                                                File.Delete(path);

                                                batchSize += fileSize;
                                                batchCount++;
                                                lastReportedFilePath = path;

                                                if (stopwatch.ElapsedMilliseconds >= 100)
                                                {
                                                    progressReporter?.Report((
                                                        batchSize,
                                                        batchCount,
                                                        lastReportedFilePath));

                                                    batchSize = 0;
                                                    batchCount = 0;
                                                    stopwatch.Restart();
                                                }
                                            }
                                        }
                                        catch (FileNotFoundException) { }
                                        catch (DirectoryNotFoundException) { }
                                        catch (Exception ex)
                                        {
                                            failures.Add(ex);
                                        }
                                    }
                                }

                                if (batchCount > 0)
                                {
                                    progressReporter?.Report((
                                        batchSize,
                                        batchCount,
                                        lastReportedFilePath));
                                }

                                if (failures.Count > 0)
                                {

                                }

                            }, cancellationToken).ConfigureAwait(false);
                        },

                        // Custom enumerate action for Admin mode
                        CustomEnumerateAction = async (target, progressReporter, cancellationToken) =>
                        {
                            return await Task.Run(() =>
                            {
                                var recycleBinRootPath = Path.Combine(
                                    selectedItem.DrivePath,
                                    "$Recycle.Bin");

                                if (!Directory.Exists(recycleBinRootPath))
                                    return (0L, 0);

                                try
                                {
                                    if ((File.GetAttributes(recycleBinRootPath) & FileAttributes.ReparsePoint) != 0)
                                        return (0L, 0);
                                }
                                catch { return (0L, 0); }

                                long totalSizeBytes = 0;
                                int totalFiles = 0;

                                foreach (string sidPath in
                                    Directory.EnumerateDirectories(recycleBinRootPath))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();

                                    try
                                    {
                                        if ((File.GetAttributes(sidPath) & FileAttributes.ReparsePoint) != 0)
                                            continue;
                                    }
                                    catch { continue; }

                                    var (sidSize, sidCount) = NativeFileEnumerator.EnumerateDirectory(
                                        sidPath,
                                        recursive: true,
                                        desktopIniSkipMode: DesktopIniSkipMode.RootOnly,
                                        fileNameFilter: null,
                                        fallbackFileFilter: null,
                                        progressReporter: progressReporter,
                                        cancellationToken: cancellationToken);

                                    totalSizeBytes += sidSize;
                                    totalFiles += sidCount;
                                }

                                return (totalSizeBytes, totalFiles);

                            }, cancellationToken).ConfigureAwait(false);
                        }
                    }],
                    "ms-appx:///Assets/CleanupItems/RecycleBin.ico",
                    "The Recycle Bins for all user accounts on this computer. Deleted files and folders stored here can normally be restored until they are permanently removed. Emptying the Recycle Bin permanently deletes these items and frees the disk space they occupy.",
                    "TRASH",
                    "shell:RecycleBinFolder",
                    true).ConfigureAwait(false);
            }

            // -------------------
            // Any disk, non-admin
            // -------------------
            else
            {
                // -----------
                // Recycle Bin
                // -----------
                await AddItem(
                    "Recycle Bin (Current User)",
                    [new CleanTarget()
                    {
                        Path = selectedItem.DrivePath,

                        // Custom deletion action for Non-Admin mode using standard Shell API
                        CustomDeleteAction = async (target, progressReporter, cancellationToken) =>
                        {
                            await Task.Run(() =>
                            {
                                unsafe
                                {
                                    cancellationToken.ThrowIfCancellationRequested();

                                    uint flags = 0x00000007;
        
                                    var rbInfo = new SHQUERYRBINFO { cbSize = (uint)sizeof(SHQUERYRBINFO) };
                                    int queryResult = PInvoke.SHQueryRecycleBin(selectedItem.DrivePath, ref rbInfo);

                                    long totalSizeToFree = rbInfo.i64Size;
                                    int totalCountToFree = (int)rbInfo.i64NumItems;

                                    // This clears the current user's partition on that specific drive
                                    int result = PInvoke.SHEmptyRecycleBin(HWND.Null, selectedItem.DrivePath, flags); 
            
                                    // If the native call succeeds (S_OK is 0), report completion to the UI
                                    if (result == 0 && totalCountToFree > 0)
                                    {
                                        progressReporter?.Report((totalSizeToFree, totalCountToFree, selectedItem.DrivePath));
                                    }
                                }
                            }, cancellationToken).ConfigureAwait(false);
                        },

                        // Custom enumerate action for Non-Admin mode
                        CustomEnumerateAction = async (target, progressReporter, cancellationToken) =>
                        {
                            return await Task.Run(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();

                                unsafe
                                {
                                    // Setup the info structure sizes
                                    var rbInfo = new SHQUERYRBINFO { cbSize = (uint)sizeof(SHQUERYRBINFO) };

                                    // Native query invoke
                                    int result = PInvoke.SHQueryRecycleBin(selectedItem.DrivePath, ref rbInfo);
                                    if (result == 0)
                                    {
                                        // We got the data instantly! Report it as a single batch to update the UI
                                        progressReporter?.Report((rbInfo.i64Size, (int)rbInfo.i64NumItems, selectedItem.DrivePath));

                                        return (rbInfo.i64Size, (int)rbInfo.i64NumItems);
                                    }
                                }

                                return (0L, 0);
                            }, cancellationToken).ConfigureAwait(false);
                        }
                    }],
                    "ms-appx:///Assets/CleanupItems/RecycleBin.ico",
                    "The Recycle Bin for the current user account. Deleted files and folders stored here can normally be restored until they are permanently removed. Emptying the Recycle Bin permanently deletes these items and frees the disk space they occupy.",
                    "TRASH",
                    "shell:RecycleBinFolder",
                    true).ConfigureAwait(false);
            }

            // -----------------------
            // System drive, non-admin
            // -----------------------
            if (isSystemDrive)
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                var windowsRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                var systemRoot = WindowsInformation.GetWindowsInstallationDrivePath();

                // ----
                // Temp
                // ----
                string tempPath = 
                    Environment.GetEnvironmentVariable("TEMP")
                    ?? Path.Combine(localAppData, "Temp");

                await AddItem(
                    "Temporary Files (Current User)",
                    [new() { Path = tempPath, Depth = SearchDepth.AllDirectories, DeleteEmptySubdirectories = true }],
                    "ms-appx:///Assets/CleanupItems/TemporaryFiles.ico",
                    "Temporary files created by applications and Windows in the current user's temporary folder. These files are intended for short-term use and are generally safe to delete after the applications that created them have closed.",
                    "APPDATA_TEMP",
                    tempPath
                ).ConfigureAwait(false);

                // ------------
                // Recent files
                // ------------
                string recentFilesPath = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
                if (string.IsNullOrEmpty(recentFilesPath))
                    recentFilesPath = Path.Combine(appData, "Microsoft", "Windows", "Recent");

                await AddItem(
                    "Recent Files (Current User)",
                    [
                        new()
                        {
                            Path = recentFilesPath,
                            Depth = SearchDepth.TopDirectoryOnly,
                            FileFilter = file =>
                                file.Extension.Equals(
                                    ".lnk",
                                    StringComparison.OrdinalIgnoreCase),
                            FileNameFilter = static name =>
                                name.EndsWith(".lnk".AsSpan(), StringComparison.OrdinalIgnoreCase),
                            CustomDeleteAction = async (target, progressReporter, cancellationToken) =>
                            {
                                await Task.Run(() =>
                                {
                                    cancellationToken.ThrowIfCancellationRequested();

                                    unsafe
                                    {
                                        // Clear Shell usage history globally.
                                        PInvoke.SHAddToRecentDocs(0, null);
                                    }

                                    // The API returns void; no actual deletion count is available.
                                    progressReporter?.Report((0L, 0, target.Path));

                                }, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    ],
                    "ms-appx:///Assets/CleanupItems/RecentFiles.ico",
                    "Shortcuts to recently opened files and documents used by File Explorer and applications. Clearing this list removes the shortcuts without affecting original files or Quick Access items.",
                    "APPDATA_MS_WIN_RECENT",
                    recentFilesPath).ConfigureAwait(false);

                // -------------------------------------
                // INET Cache (Temporary Internet Files)
                // -------------------------------------
                string inetCachePath = Environment.GetFolderPath(Environment.SpecialFolder.InternetCache);

                if (string.IsNullOrEmpty(inetCachePath))
                    inetCachePath = Path.Combine(localAppData, "Microsoft", "Windows", "INetCache");

                await AddItem(
                    "Temporary Internet Files",
                    [new() { Path = inetCachePath, Depth = SearchDepth.AllDirectories, DeleteEmptySubdirectories = true }],
                    "ms-appx:///Assets/CleanupItems/TemporaryInternetFiles.ico",
                    "(Obsolete) Contains cached web content used by Internet Explorer and other legacy components.",
                    "LOCALAPPDATA_MS_WIN_INETCACHE", inetCachePath).ConfigureAwait(false);

                // --------------
                // Explorer cache
                // --------------
                string explorerCachePath = Path.Combine(localAppData, "Microsoft", "Windows", "Explorer");

                await AddItem(
                    "Thumbnails",
                    [new CleanTarget()
                    {
                        Path = explorerCachePath,

                        // Thumbnail dbs live strictly in the root of this folder
                        Depth = SearchDepth.TopDirectoryOnly, 

                        // Match only thumbcache and iconcache files, ignoring explorer configuration registries
                        FileFilter = (file) =>
                        {
                            string name = file.Name.ToUpperInvariant();
                            return (name.StartsWith("THUMBCACHE_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ICONCACHE_", StringComparison.OrdinalIgnoreCase))
                                && name.EndsWith(".DB", StringComparison.OrdinalIgnoreCase);
                        },
                        FileNameFilter = static name =>
                            (name.StartsWith("THUMBCACHE_".AsSpan(), StringComparison.OrdinalIgnoreCase)
                                || name.StartsWith("ICONCACHE_".AsSpan(), StringComparison.OrdinalIgnoreCase))
                            && name.EndsWith(".DB".AsSpan(), StringComparison.OrdinalIgnoreCase),

                        // Custom Delete Action (Explorer locks these files so they need special handling not to throw)
                        CustomDeleteAction = async (target, progressReporter, cancellationToken) =>
                        {
                            await Task.Run(() =>
                            {
                                if (!Directory.Exists(target.Path)) return;

                                var dirInfo = new DirectoryInfo(target.Path);

                                var options = new EnumerationOptions
                                {
                                    IgnoreInaccessible = true,
                                    RecurseSubdirectories = target.Depth == SearchDepth.AllDirectories,
                                    AttributesToSkip = FileAttributes.ReparsePoint // Keep it safe from symlink traps
                                };

                                long batchSize = 0;
                                int batchCount = 0;
                                string lastReportedFilePath = string.Empty;
                                var stopwatch = System.Diagnostics.Stopwatch.StartNew();

                                foreach (FileInfo file in dirInfo.EnumerateFiles("*", options))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();

                                    // Apply the filter so it doesn't touch other Explorer files
                                    if (target.FileFilter(file))
                                    {
                                        try
                                        {
                                            long fileSize = file.Length;

                                            // Strip readonly/system attributes just in case
                                            if (file.Attributes != FileAttributes.Normal)
                                            {
                                                file.Attributes = FileAttributes.Normal;
                                            }

                                            file.Delete();

                                            // Only track progress metrics if the deletion was successful
                                            batchSize += fileSize;
                                            batchCount++;
                                            lastReportedFilePath = file.FullName;

                                            if (stopwatch.ElapsedMilliseconds > 100)
                                            {
                                                progressReporter?.Report((batchSize, batchCount, lastReportedFilePath));

                                                batchSize = 0;
                                                batchCount = 0;
                                                stopwatch.Restart();
                                            }
                                        }
                                        catch (IOException)
                                        {
                                            // File is locked by Explorer for reasons™️
                                        }
                                        catch (UnauthorizedAccessException) { /* Insufficient permissions */ }
                                    }
                                }

                                // Flush any remaining completed deletions left in the final batch window
                                if (batchCount > 0)
                                {
                                    progressReporter?.Report((batchSize, batchCount, lastReportedFilePath));
                                }
                            }, cancellationToken).ConfigureAwait(false);
                        }
                    }],
                    "ms-appx:///Assets/CleanupItems/Thumbnails.ico",
                    "Contains cached thumbnail previews for images, videos, and documents.",
                    "MS_WIN_EXPLORER_THUMBNAILS",
                    explorerCachePath).ConfigureAwait(false);

                // ------------------
                // WER (Current User)
                // ------------------
                string userWerPath = Path.Combine(localAppData, "Microsoft", "Windows", "WER");

                var currentUserWerTargets = new[]
                {
                    new CleanTarget() { Path = Path.Combine(userWerPath, "ReportQueue"), Depth = SearchDepth.AllDirectories },
                    new CleanTarget() { Path = Path.Combine(userWerPath, "ReportArchive"), Depth = SearchDepth.AllDirectories }
                };

                await AddItem(
                    "Windows Error Reporting (Current User)",
                    currentUserWerTargets,
                    "ms-appx:///Assets/CleanupItems/WindowsErrorReporting.ico",
                    "Stores diagnostic reports generated when applications or the system encounter errors.",
                    "WER_CURRENTUSER",
                    userWerPath
                    ).ConfigureAwait(false);

                // ---------
                // Downloads
                // ---------
                Guid downloadsGuid = new Guid("374DE290-123F-4565-9164-39C4925E467B");
                string downloadsPath;

                unsafe
                {
                    int hresult = PInvoke.SHGetKnownFolderPath(
                        downloadsGuid,
                        0,
                        null,
                        out var path);

                    using (path)
                    {
                        string? resolved = hresult == 0 && path is { IsInvalid: false }
                            ? Marshal.PtrToStringUni(path.DangerousGetHandle())
                            : null;

                        downloadsPath = !string.IsNullOrWhiteSpace(resolved)
                            ? resolved
                            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                    }
                }

                await AddItem(
                    "Downloads Folder (Current User)",
                    [new() { Path = downloadsPath, Depth = SearchDepth.AllDirectories, DeleteEmptySubdirectories = true }],
                    "ms-appx:///Assets/CleanupItems/Downloads.ico",
                    "Default location for files downloaded from the internet or transferred from other devices.",
                    "DOWNLOADS",
                    downloadsPath,
                    false).ConfigureAwait(false);

                // --------------------
                // DirectX Shader Cache
                // --------------------
                var shaderTargets = new List<CleanTarget>();

                string d3dCache = Path.Combine(localAppData, "D3DSCache");
                if (Directory.Exists(d3dCache))
                    shaderTargets.Add(new CleanTarget() { Path = d3dCache, Depth = SearchDepth.AllDirectories });

                string dx12Cache = Path.Combine(localAppData, "Microsoft", "DirectX");
                if (Directory.Exists(dx12Cache))
                    shaderTargets.Add(new CleanTarget() { Path = dx12Cache, Depth = SearchDepth.AllDirectories });

                string nvidiaCache = Path.Combine(localAppData, "NVIDIA", "DXCache");
                if (Directory.Exists(nvidiaCache))
                    shaderTargets.Add(new CleanTarget() { Path = nvidiaCache, Depth = SearchDepth.AllDirectories });

                string amdCache = Path.Combine(localAppData, "AMD", "DxCache");
                if (Directory.Exists(amdCache))
                    shaderTargets.Add(new CleanTarget() { Path = amdCache, Depth = SearchDepth.AllDirectories });

                await AddItem(
                    "DirectX Shader Cache",
                    [..shaderTargets],
                    "ms-appx:///Assets/CleanupItems/DirectX.ico",
                    "Holds precompiled shader files used by graphics drivers and DirectX to enhance rendering performance and reduce game stutter.",
                    "DIRECTX_SHADER_CACHE",
                    dx12Cache,
                    false).ConfigureAwait(false);

                // --------
                // Browsers
                // --------
                var eng = new BrowserScannerEngine();
                var browsers = await eng.EnumerateBrowsersAsync().ConfigureAwait(false);
                lock (discoveredItems)
                {
                    discoveredItems.AddRange(browsers);
                }

                // -------------------
                // System drive, admin
                // -------------------
                if (isRunningAsAdmin)
                {
                    // ------------------------
                    // Downloaded Program Files
                    // ------------------------
                    string dpfPath = Path.Combine(windowsRoot, "Downloaded Program Files");

                    var dpfTargets = Directory.Exists(dpfPath)
                        ? [ new CleanTarget() { Path = dpfPath, Depth = SearchDepth.TopDirectoryOnly, DeleteEmptySubdirectories = true } ]
                        : Array.Empty<CleanTarget>();

                    await AddItem(
                        "Downloaded Program Files",
                        dpfTargets,
                        "ms-appx:///Assets/CleanupItems/DownloadedProgramFiles.ico",
                        "(Obsolete) Stores legacy ActiveX controls and Java applets downloaded from the internet in older versions of Windows.",
                        "DOWNLOADED_PROGRAM_FILES",
                        dpfPath,
                        true).ConfigureAwait(false);

                    // ------------
                    // WER (System)
                    // ------------
                    string systemWerPath = Path.Combine(programData, "Microsoft", "Windows", "WER");

                    var systemWerTargets = new List<CleanTarget>();
                    string sysQueue = Path.Combine(systemWerPath, "ReportQueue");
                    string sysArchive = Path.Combine(systemWerPath, "ReportArchive");

                    if (Directory.Exists(sysQueue))
                        systemWerTargets.Add(new CleanTarget() { Path = sysQueue, Depth = SearchDepth.AllDirectories });

                    if (Directory.Exists(sysArchive))
                        systemWerTargets.Add(new CleanTarget() { Path = sysArchive, Depth = SearchDepth.AllDirectories });

                    await AddItem(
                        "System Created Windows Error Reporting",
                        [..systemWerTargets],
                        "ms-appx:///Assets/CleanupItems/WindowsErrorReporting.ico",
                        "Stores system-wide diagnostic reports and memory dumps generated when background services or the operating system crash.",
                        "WER_SYSTEM",
                        systemWerPath,
                        false).ConfigureAwait(false);

                    // --------
                    // Prefetch
                    // --------
                    string prefetchPath = Path.Combine(windowsRoot, "Prefetch");

                    var prefetchTargets = Directory.Exists(prefetchPath)
                        ? [ new CleanTarget() { Path = prefetchPath, Depth = SearchDepth.TopDirectoryOnly } ]
                        : Array.Empty<CleanTarget>();

                    await AddItem(
                        "Prefetch",
                        prefetchTargets,
                        "ms-appx:///Assets/CleanupItems/Prefetch.ico",
                        "Stores application execution history. Cleaning this can free up space, but may temporarily slow down application launch times while Windows rebuilds the cache.",
                        "PREFETCH",
                        prefetchPath,
                        false).ConfigureAwait(false);

                    // ---------------------
                    // Delivery Optimization
                    // ---------------------
                    string wdoCachePath = Path.Combine(windowsRoot, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache");

                    var wdoTargets = Directory.Exists(wdoCachePath)
                        ? [ new CleanTarget() { Path = wdoCachePath, Depth = SearchDepth.AllDirectories, DeleteEmptySubdirectories = true } ]
                        : Array.Empty<CleanTarget>();

                    await AddItem(
                        "Delivery Optimization Cache",
                        wdoTargets,
                        "ms-appx:///Assets/CleanupItems/DeliveryOptimization.ico",
                        "Holds downloaded update files used for peer-to-peer delivery across local network devices to save internet bandwidth.",
                        "DELIVERY_OPTIMIZATION_CACHE",
                        wdoCachePath,
                        false).ConfigureAwait(false);

                    // -----------------------------
                    // Windows Update Download Cache
                    // -----------------------------
                    string updateStagingPath = Path.Combine(windowsRoot, "SoftwareDistribution", "Download");

                    var updateTargets = Directory.Exists(updateStagingPath)
                        ? [ new CleanTarget() { Path = updateStagingPath, Depth = SearchDepth.AllDirectories, DeleteEmptySubdirectories = true } ]
                        : Array.Empty<CleanTarget>();

                    await AddItem(
                        "Windows Update Download Cache",
                        updateTargets,
                        "ms-appx:///Assets/CleanupItems/WindowsUpdate.ico",
                        "Contains downloaded installation files for Windows Updates. It is safe to clear this folder to free up space after updates have been successfully installed.",
                        "WINDOWS_UPDATE_DOWNLOADS",
                        updateStagingPath,
                        false).ConfigureAwait(false);

                    // -------------------
                    // Windows Update Logs
                    // -------------------
                    string winUpdateLogPath = Path.Combine(windowsRoot, "Logs", "WindowsUpdate");

                    var logTargets = Directory.Exists(winUpdateLogPath)
                        ? [ new CleanTarget() { Path = winUpdateLogPath, Depth = SearchDepth.TopDirectoryOnly } ]
                        : Array.Empty<CleanTarget>();

                    await AddItem(
                        "Windows Update Logs",
                        logTargets,
                        "ms-appx:///Assets/CleanupItems/Logs.ico",
                        "Contains diagnostic event tracing log files (.etl) generated during the Windows Update process.",
                        "WIN_UPDATE_LOGS",
                        winUpdateLogPath,
                        true).ConfigureAwait(false);

                    // --------------------------------------------
                    // Windows.old (Previous Windows Installations)
                    // --------------------------------------------
                    string windowsOldPath = Path.Combine(systemRoot, "Windows.old");

                    CleanTarget[] windowsOldTargets;
                    if (Directory.Exists(windowsOldPath))
                        windowsOldTargets = new[] { new WindowsOldCleanTarget() { Path = windowsOldPath } };
                    else
                        windowsOldTargets = Array.Empty<CleanTarget>();

                    await AddItem(
                        "Previous Windows Installations",
                        windowsOldTargets,
                        "ms-appx:///Assets/CleanupItems/PreviousWindowsInstallations.ico",
                        "Stores system configuration files and data from previous versions of Windows. Wiping this prevents rollback capabilities but reclaims massive amounts of storage.",
                        "WINDOWS_OLD",
                        windowsOldPath,
                        false).ConfigureAwait(false);

                    // ------------------------------
                    // Memory dump files (MEMORY.DMP)
                    // ------------------------------
                    string mainDumpFile = Path.Combine(windowsRoot, "MEMORY.DMP");
                    var mainDumpTargets = File.Exists(mainDumpFile)
                        ? [ new CleanTarget() { Path = mainDumpFile, Depth = SearchDepth.TopDirectoryOnly } ]
                        : Array.Empty<CleanTarget>();

                    await AddItem(
                        "System Error Memory Dump Files",
                        mainDumpTargets,
                        "ms-appx:///Assets/CleanupItems/SystemLog.ico",
                        "Captures the full contents of system memory during a crash for diagnostic analysis. These files can be massive.",
                        "MEMORY_DUMP",
                        windowsRoot,
                        false).ConfigureAwait(false);

                    // --------------------------------
                    // Minidump files (Minidump folder)
                    // --------------------------------
                    string miniDumpFolder = Path.Combine(windowsRoot, "Minidump");
                    var miniDumpTargets = Directory.Exists(miniDumpFolder)
                        ? [ new CleanTarget() { Path = miniDumpFolder, Depth = SearchDepth.AllDirectories } ]
                        : Array.Empty<CleanTarget>();

                    await AddItem(
                        "System Error Minidump Files",
                        miniDumpTargets,
                        "ms-appx:///Assets/CleanupItems/SystemLog.ico",
                        "Contains smaller individual memory dump files created during historical system crashes.",
                        "MINIDUMP",
                        windowsRoot,
                        false).ConfigureAwait(false);

                    // -------------------
                    // Temp files (System)
                    // -------------------
                    string systemTempPath = Path.Combine(windowsRoot, "Temp");

                    var tempTargets = Directory.Exists(systemTempPath)
                        ? [ new CleanTarget() { Path = systemTempPath, Depth = SearchDepth.AllDirectories, DeleteEmptySubdirectories = true } ]
                        : Array.Empty<CleanTarget>();

                    await AddItem(
                        "Temporary Windows Installation Files",
                        tempTargets,
                        "ms-appx:///Assets/CleanupItems/TemporaryFiles.ico",
                        "Contains temporary scratch files used by the operating system, Windows Update, and system services during installation and maintenance tasks.",
                        "WINDOWS_TEMP",
                        systemTempPath,
                        false).ConfigureAwait(false);
                }
            }
        }, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (token.IsCancellationRequested)
            return;

        // Back on the UI thread: bulk add to the ObservableCollection to prevent UI stutter
        await LoadPropertiesAsync(discoveredItems, token).ConfigureAwait(false);
    }

    private static readonly long ProgressThrottleTicks = (long)(Stopwatch.Frequency * 0.15);

    private sealed class ThrottledScanProgress : IProgress<(long size, int count, string itemPath)>
    {
        private readonly object _gate = new();
        private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;
        private readonly CancellationToken _token;
        private readonly Action<long, int, string> _onApply;
        private long _pendingSize;
        private int _pendingCount;
        private string _pendingPath = string.Empty;
        private long _lastDispatchTimestamp = Stopwatch.GetTimestamp() - ProgressThrottleTicks;
        private bool _dispatchScheduled;

        public ThrottledScanProgress(
            Microsoft.UI.Dispatching.DispatcherQueue? dispatcher,
            CancellationToken token,
            Action<long, int, string> onApply)
        {
            _dispatcher = dispatcher;
            _token = token;
            _onApply = onApply;
        }

        public void Report((long size, int count, string itemPath) value)
        {
            if (_token.IsCancellationRequested)
                return;

            bool shouldDispatch = false;
            lock (_gate)
            {
                _pendingSize += value.size;
                _pendingCount += value.count;
                if (!string.IsNullOrEmpty(value.itemPath))
                    _pendingPath = value.itemPath;

                long now = Stopwatch.GetTimestamp();
                if (!_dispatchScheduled && now - _lastDispatchTimestamp >= ProgressThrottleTicks)
                {
                    _lastDispatchTimestamp = now;
                    _dispatchScheduled = true;
                    shouldDispatch = true;
                }
            }

            if (shouldDispatch)
            {
                if (_dispatcher != null && !_dispatcher.HasThreadAccess)
                {
                    if (!_dispatcher.TryEnqueue(FlushOnUiThread))
                    {
                        lock (_gate)
                        {
                            _dispatchScheduled = false;
                        }
                    }
                }
                else
                {
                    FlushOnUiThread();
                }
            }
        }

        public void FlushOnUiThread()
        {
            long size;
            int count;
            string path;
            lock (_gate)
            {
                size = _pendingSize;
                count = _pendingCount;
                path = _pendingPath;
                _pendingSize = 0;
                _pendingCount = 0;
                _dispatchScheduled = false;
            }

            if (_token.IsCancellationRequested)
                return;

            if (count > 0 || size > 0)
                _onApply(size, count, path);
        }
    }

    private async Task LoadPropertiesAsync(List<CleanItem> discoveredItems, CancellationToken token)
    {
        var dispatcher = App.MainWindow?.DispatcherQueue ?? App.UIDispatcher;

        MaxProgress = discoveredItems.Count;
        CurrentProgress = 0;
        CurrentOperation = "Indexing items...";

        var indexingTasks = new List<Task>();
        long lastCurrentTaskTimestamp = 0;

        foreach (var item in discoveredItems)
        {
            if (token.IsCancellationRequested)
                break;

            CleanItems.Add(item);

            var progress = new ThrottledScanProgress(dispatcher, token, (size, count, path) =>
            {
                long now = Stopwatch.GetTimestamp();
                if (!string.IsNullOrEmpty(path) &&
                    (lastCurrentTaskTimestamp == 0 || now - lastCurrentTaskTimestamp >= ProgressThrottleTicks))
                {
                    CurrentTask = path;
                    lastCurrentTaskTimestamp = now;
                }

                item.Size += size;
                item.FileCount += count;
                FilesSize += size;
                FilesCount += count;
            });

            var task = Task.Run(async () =>
            {
                foreach (var target in item.CleanTargets)
                {
                    // Pass our throttled UI-bound progress reporter down to the scanner
                    var (finalSize, finalCount) = await target.EnumerateAsync(progress, token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested)
                    return;

                // Flush remaining coalesced totals and flip the flag once this item finishes
                if (dispatcher != null)
                {
                    await dispatcher.EnqueueAsync(() =>
                    {
                        if (!token.IsCancellationRequested)
                        {
                            progress.FlushOnUiThread();
                            item.IsEnumerated = true;
                            CurrentProgress++;
                        }
                    }).ConfigureAwait(false);
                }
            }, token);

            indexingTasks.Add(task);
        }

        try
        {
            await Task.WhenAll(indexingTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Suppress expected cancellation exceptions gracefully
        }

        if (!token.IsCancellationRequested && dispatcher != null)
        {
            await dispatcher.EnqueueAsync(() =>
            {
                if (!token.IsCancellationRequested)
                {
                    CurrentProgress = 0;
                    CurrentTask = "Done.";
                    CurrentOperation = "Idle";
                }
            }).ConfigureAwait(false);
        }
    }

    private static readonly Guid CLSID_TaskbarList =
        new(0x56fdf344, 0xfd6d, 0x11d0,
            0x95, 0x8a, 0x00, 0x60, 0x97, 0xc9, 0xa0, 0x90);

    [RelayCommand]
    public async Task DeleteAsync()
    {
        if (!CanItemsBeClicked)
            return;

        // 1. Gather up all targets that the user actually selected to clean
        var activeTargets = CleanItems
            .Where(item => item.IsChecked)
            .SelectMany(item => item.CleanTargets)
            .ToList();

        var itemTargets = CleanItems
            .Where(item => item.IsChecked)
            .ToList();

        if (activeTargets.Count == 0) return;

        var xamlRoot = App.MainWindow?.Content?.XamlRoot;
        if (xamlRoot == null) return;

        CanItemsBeClicked = false;

        try
        {
            // Calculate total operations to process (matches our file counts from enumeration)
            int totalFilesToClean = itemTargets.Sum(t => t.FileCount);

            // 2. Set up Cancellation and Window Closing Guards
            using var cts = new CancellationTokenSource();

            TypedEventHandler<AppWindow, AppWindowClosingEventArgs> preventCloseHandler = (s, e) => e.Cancel = true;
            if (App.MainWindow != null)
            {
                App.MainWindow.AppWindow.Closing += preventCloseHandler;
            }

            // 3. Build out the live progress UI layout completely in code
            var statusText = new TextBlock
            {
                Text = "Preparing cleanup...",
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = totalFilesToClean,
                Value = 0,
                IsIndeterminate = totalFilesToClean == 0
            };

            var contentPanel = new StackPanel { Spacing = 8 };
            contentPanel.Children.Add(statusText);
            contentPanel.Children.Add(progressBar);

            var progressDialog = new ContentDialog
            {
                Title = "Cleaning...",
                Content = contentPanel,
                SecondaryButtonText = "Cancel",
                XamlRoot = xamlRoot
            };

            progressDialog.SecondaryButtonClick += (s, e) =>
            {
                cts.Cancel();
            };

            // 4. Setup Progress Aggregator to report back safely to the UI thread
            long aggregatedBytesFreed = 0;
            int aggregatedFilesFreed = 0;

            using ComPtr<ITaskbarList3> taskbarList = default;
            var clsid = CLSID_TaskbarList;
            bool hasTaskbarList = false;
            bool cleaningCompleted = false;

            unsafe
            {
                var hr = taskbarList.CoCreateInstance(
                    &clsid,
                    null,
                    CLSCTX.CLSCTX_INPROC_SERVER);

                if (hr.Succeeded && !taskbarList.IsNull)
                {
                    hasTaskbarList = taskbarList.Get()->HrInit().Succeeded;
                }
            }

            long lastDeleteUiUpdateTimestamp = 0;
            var progressReporter = new Progress<(long size, int count, string itemPath)>(data =>
            {
                if (cleaningCompleted)
                    return;

                aggregatedBytesFreed += data.size;
                aggregatedFilesFreed += data.count;

                long now = Stopwatch.GetTimestamp();
                if (lastDeleteUiUpdateTimestamp != 0 && now - lastDeleteUiUpdateTimestamp < ProgressThrottleTicks)
                    return;

                lastDeleteUiUpdateTimestamp = now;

                // Keep progress bar bounded in case file discrepancies happen mid-run
                progressBar.Value = Math.Min(aggregatedFilesFreed, progressBar.Maximum);

                if (hasTaskbarList && !taskbarList.IsNull && App.MainWindow != null)
                {
                    var hwnd = new HWND(App.MainWindow.GetWindowHandle());
                    unsafe
                    {
                        taskbarList.Get()->SetProgressState(hwnd, TBPFLAG.TBPF_NORMAL);
                        taskbarList.Get()->SetProgressValue(
                            hwnd,
                            (ulong)aggregatedFilesFreed,
                            (ulong)progressBar.Maximum
                        );
                    }
                }

                statusText.Text = data.itemPath;
                ToolTipService.SetToolTip(statusText, data.itemPath);
            });

            // Show the progress dialog without awaiting its full completion block yet
            var dialogTask = progressDialog.ShowAsync().AsTask();

            bool isCancelled = false;

            // 5. Run the core background cleaning engine loops, returning to the UI STA thread for COM & XAML
            try
            {
                foreach (var target in activeTargets)
                {
                    if (cts.IsCancellationRequested)
                    {
                        isCancelled = true;
                        break;
                    }

                    try
                    {
                        await target.ExecuteCleanAsync(progressReporter, cts.Token).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException)
                    {
                        isCancelled = true;
                        break;
                    }
                    catch
                    {
                        // Engine skips individual locked targets cleanly
                    }
                }
            }
            finally
            {
                if (hasTaskbarList && !taskbarList.IsNull && App.MainWindow != null)
                {
                    var hwnd = new HWND(App.MainWindow.GetWindowHandle());
                    unsafe
                    {
                        taskbarList.Get()->SetProgressState(hwnd, TBPFLAG.TBPF_NOPROGRESS);
                    }
                }

                cleaningCompleted = true;
                hasTaskbarList = false;

                // 6. Clean up hooks and dismiss live tracking UI
                if (App.MainWindow != null)
                {
                    App.MainWindow.AppWindow.Closing -= preventCloseHandler;
                }

                progressDialog.Hide();
                await dialogTask.ConfigureAwait(true);
            }

            // 7. Refresh the UI elements behind the scenes
            if (SelectedDriveIndex >= 0 && SelectedDriveIndex < DriveItems.Count)
            {
                await RefreshCleanupListAsync(DriveItems[SelectedDriveIndex]).ConfigureAwait(true);
            }

            // 8. Present success validation modal to user if they didn't abort execution
            if (!isCancelled && App.MainWindow?.Content?.XamlRoot != null)
            {
                var completionDialog = new ContentDialog
                {
                    Title = "All done!",
                    Content = $"Cleaned {aggregatedFilesFreed:N0} files ({FormatBytes(aggregatedBytesFreed)})",
                    PrimaryButtonText = "Ok",
                    XamlRoot = App.MainWindow.Content.XamlRoot
                };

                await completionDialog.ShowAsync();
            }
        }
        finally
        {
            CanItemsBeClicked = true;
        }
    }

    /// <summary>
    /// Converts raw disk capacities into clean human-readable binary byte string formats.
    /// </summary>
    private static string FormatBytes(long bytes)
    {
        string[] suffixes = ["B", "KB", "MB", "GB", "TB", "PB"];
        int counter = 0;
        double number = Math.Max(0, bytes);

        while (number >= 1024 && counter < suffixes.Length - 1)
        {
            number /= 1024;
            counter++;
        }

        return counter == 0
            ? $"{(long)number:N0} {suffixes[counter]}"
            : $"{number:N2} {suffixes[counter]}";
    }

    [RelayCommand]
    public async Task ViewFilesAsync(int index)
    {
        if (index < 0 || index >= CleanItems.Count)
            return;

        var targetPath = CleanItems[index].LaunchTargetPath;

        try
        {
            if (string.IsNullOrWhiteSpace(targetPath))
                throw new InvalidOperationException("Target path is empty.");

            if (targetPath.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = targetPath,
                    UseShellExecute = true
                });
                return;
            }

            var folderPath = File.Exists(targetPath)
                ? Path.GetDirectoryName(targetPath)
                : targetPath;

            if (string.IsNullOrWhiteSpace(folderPath) || !await Launcher.LaunchFolderPathAsync(folderPath))
            {
                if (App.MainWindow != null)
                {
                    await App.MainWindow.ShowMessageDialogAsync(
                        "The contents of this item cannot be viewed.",
                        "No access").ConfigureAwait(true);
                }
            }
        }
        catch
        {
            if (App.MainWindow != null)
            {
                await App.MainWindow.ShowMessageDialogAsync(
                    "The contents of this item cannot be viewed.",
                    "No access").ConfigureAwait(true);
            }
        }
    }
}