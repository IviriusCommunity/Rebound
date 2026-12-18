// Copyright (C) Ivirius(TM) Community 2020 - 2025. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rebound.Cleanup.DiskAnalyzer.Ntfs;
using Rebound.Cleanup.Items;
using Rebound.Cleanup.ViewModels;
using Rebound.Core;
using Rebound.Core.UI;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TerraFX.Interop.Windows;
using Windows.System;
using static TerraFX.Interop.Windows.Windows;

namespace Rebound.Cleanup.Views;

internal sealed partial class MainPage : Page
{
    private MainViewModel ViewModel { get; } = new MainViewModel();

    public MainPage()
    {
        InitializeComponent();
        Loaded += MainPage_Loaded;
        Unloaded += MainPage_Unloaded;
    }

    private bool _init = true;
    private readonly HashSet<CleanItem> _subscribedCleanItems = [];

    private async void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainPage_Loaded;

        await Task.Yield(); // Ensure the UI is fully loaded before proceeding

        ViewModel._listener.SettingChanged += _listener_SettingChanged;
        ViewModel.UpdateSettings();
        ViewModel.CleanItems.CollectionChanged += CleanItems_CollectionChanged;

        await CleanupReloadItems().ConfigureAwait(true);

        RefreshSelectedFilesCountAndSize();
        _init = false;
    }

    public void SelectDrive(string driveRoot)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var index = ViewModel.FindDriveIndex(driveRoot);
            if (index >= 0 && index != ViewModel.SelectedDriveIndex)
                ViewModel.SelectedDriveIndex = index;
        });
    }

    private void _listener_SettingChanged(object? sender, Core.Settings.SettingChangedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(ViewModel.UpdateSettings);
    }

    private void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        Unloaded -= MainPage_Unloaded;
        ViewModel._listener.SettingChanged -= _listener_SettingChanged;
        ViewModel.CleanItems.CollectionChanged -= CleanItems_CollectionChanged;
        UnsubscribeAllCleanItems();
    }

    private void UnsubscribeAllCleanItems()
    {
        foreach (var item in _subscribedCleanItems)
        {
            item.PropertyChanged -= CleanItem_PropertyChanged;
        }
        _subscribedCleanItems.Clear();
    }

    private void CleanItems_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                UnsubscribeAllCleanItems();
                foreach (var item in ViewModel.CleanItems)
                {
                    if (_subscribedCleanItems.Add(item))
                        item.PropertyChanged += CleanItem_PropertyChanged;
                }
            }
            else
            {
                if (e.OldItems != null)
                {
                    foreach (var item in e.OldItems)
                    {
                        if (item is CleanItem cleanItem && _subscribedCleanItems.Remove(cleanItem))
                            cleanItem.PropertyChanged -= CleanItem_PropertyChanged;
                    }
                }
                if (e.NewItems != null)
                {
                    foreach (var item in e.NewItems)
                    {
                        if (item is CleanItem cleanItem && _subscribedCleanItems.Add(cleanItem))
                            cleanItem.PropertyChanged += CleanItem_PropertyChanged;
                    }
                }
            }
            if (!_init)
                RefreshSelectedFilesCountAndSize();
        });
    }

    private void CleanItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is CleanItem cleanItem && e.PropertyName is nameof(cleanItem.IsChecked) or nameof(cleanItem.FileCount) or nameof(cleanItem.Size))
            RefreshSelectedFilesCountAndSize();
    }

    [RelayCommand]
    public async Task RefreshAsync()
        => await CleanupReloadItems().ConfigureAwait(false);

    [RelayCommand]
    public static void LegacyDiskCleanup()
        => (Application.Current as App)?.LaunchLegacy(string.Empty);

    [RelayCommand]
    public static void Close() => App.MainWindow?.Close();

    private async Task CleanupReloadItems()
    {
        if (ViewModel.SelectedDriveIndex < 0 || ViewModel.SelectedDriveIndex >= ViewModel.DriveItems.Count)
            return;

        await ViewModel.RefreshCleanupListAsync(ViewModel.DriveItems[ViewModel.SelectedDriveIndex]).ConfigureAwait(true);
    }

    private void RefreshSelectedFilesCountAndSize()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ViewModel.SelectedFilesCount = 0;
            ViewModel.SelectedFilesSize = 0;
            foreach (var selectedItem in ViewModel.CleanItems)
            {
                if (selectedItem.IsChecked)
                {
                    ViewModel.SelectedFilesCount += selectedItem.FileCount;
                    ViewModel.SelectedFilesSize += selectedItem.Size;
                }
            }
        });
    }

    /*private unsafe void Stuff()
    {
        using var volume = NtfsVolume.Open('C');
        HANDLE hVolume = volume._handle;

        // ==========================================================
        // STEP 1: Query Exact Volume Bounds (No More Guessing)
        // ==========================================================
        NTFS_VOLUME_DATA_BUFFER volData = default;
        uint bytesReturned = 0;

        int volSuccess = DeviceIoControl(
            hVolume,
            FSCTL.FSCTL_GET_NTFS_VOLUME_DATA,
            null, 0,
            &volData, (uint)sizeof(NTFS_VOLUME_DATA_BUFFER),
            &bytesReturned,
            null
        );

        if (volSuccess == 0)
            throw new Win32Exception((int)GetLastError());

        uint recordSize = volData.BytesPerFileRecordSegment;
        uint maxRecords = (uint)(volData.MftValidDataLength / recordSize);

        // Allocate unified unmanaged memory slab
        nuint allocationSize = (nuint)(maxRecords * (uint)sizeof(DiskNode));
        DiskNode* flatTree = (DiskNode*)NativeMemory.AllocZeroed(allocationSize);

        if (flatTree == null)
            return;

        long completedRecordsCounter = 0;
        int isScanningFinished = 0;

        // ==========================================================
        // STEP 2: Start the Live Progress Thread
        // ==========================================================
        Thread progressThread = new Thread(() =>
        {
            while (Volatile.Read(ref isScanningFinished) == 0)
            {
                long completed = Volatile.Read(ref completedRecordsCounter);
                double percentage = ((double)completed / maxRecords) * 100.0;

                ReboundLogger.WriteToLog(
                    "Indexing",
                    $"Progress: {percentage:F2}% ({completed:N0} / {maxRecords:N0} records)",
                    LogMessageSeverity.Warning
                );
                Thread.Sleep(250); // Log 4 times a second to keep output clean
            }
        })
        { IsBackground = true };
        progressThread.Start();

        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            // ==========================================================
            // STEP 3: Multi-Threaded Parallel Extraction (Saturate CPU)
            // ==========================================================
            int recordStrideChunk = 4000;
            int totalChunks = (int)Math.Ceiling((double)maxRecords / recordStrideChunk);

            Parallel.For(0, totalChunks, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, chunkIndex =>
            {
                uint startRecord = (uint)(chunkIndex * recordStrideChunk);
                uint endRecord = Math.Min(startRecord + (uint)recordStrideChunk, maxRecords);

                uint outputBufferSize = (uint)sizeof(NTFS_FILE_RECORD_OUTPUT_BUFFER) + recordSize;
                byte* stackBuffer = stackalloc byte[(int)outputBufferSize];
                NTFS_FILE_RECORD_INPUT_BUFFER input = default;

                long localCompletedCount = 0;

                for (uint recordId = startRecord; recordId < endRecord; recordId++)
                {
                    input.FileReferenceNumber = (long)recordId;
                    uint returned = 0;

                    int success = DeviceIoControl(hVolume, FSCTL.FSCTL_GET_NTFS_FILE_RECORD, &input, (uint)sizeof(NTFS_FILE_RECORD_INPUT_BUFFER), stackBuffer, outputBufferSize, &returned, null);
                    localCompletedCount++;

                    if (success == 0) continue;

                    byte* recordPayloadPtr = stackBuffer + sizeof(NTFS_FILE_RECORD_OUTPUT_BUFFER);
                    NtfsFileRecordHeader* header = (NtfsFileRecordHeader*)recordPayloadPtr;
                    if (header->Magic != 0x454C4946) continue;

                    byte* p = recordPayloadPtr + header->FirstAttributeOffset;
                    ulong parentRecordId = 0;
                    long fileSize = 0;
                    byte isDirectory = (byte)((header->Flags & 0x02) != 0 ? 1 : 0);

                    while (true)
                    {
                        NtfsAttributeHeader* attribute = (NtfsAttributeHeader*)p;
                        if (attribute->Type == 0xFFFFFFFF || attribute->Length == 0) break;

                        if (attribute->Type == 0x30) // $FILE_NAME
                        {
                            ushort payloadOffset = *(ushort*)((byte*)attribute + 20);
                            byte* payload = (byte*)attribute + payloadOffset;
                            parentRecordId = (*(ulong*)payload) & 0xFFFFFFFFFFFF;
                        }
                        else if (attribute->Type == 0x80) // $DATA
                        {
                            byte isNonResident = *((byte*)attribute + 8);
                            fileSize = (isNonResident == 0) ? *(uint*)((byte*)attribute + 16) : *(long*)((byte*)attribute + 48);
                        }
                        p += attribute->Length;
                    }

                    flatTree[recordId].ParentId = parentRecordId;
                    flatTree[recordId].Size = fileSize;
                    flatTree[recordId].IsDirectory = isDirectory;

                    // Atomic list injection link
                    if (parentRecordId > 0 && parentRecordId < maxRecords && parentRecordId != recordId)
                    {
                        ulong* firstChildPtr = &flatTree[parentRecordId].FirstChildId;
                        ulong oldFirstChild;
                        do
                        {
                            oldFirstChild = Volatile.Read(ref *firstChildPtr);
                            flatTree[recordId].NextSiblingId = oldFirstChild;
                        }
                        while (Interlocked.CompareExchange(ref *(long*)firstChildPtr, (long)recordId, (long)oldFirstChild) != (long)oldFirstChild);
                    }
                }

                Interlocked.Add(ref completedRecordsCounter, localCompletedCount);
            });

            // Kill progress monitor thread
            Volatile.Write(ref isScanningFinished, 1);
            progressThread.Join();

            // ==========================================================
            // STEP 4: The WizTree Size Roll-Up Pass
            // ==========================================================
            for (int i = (int)maxRecords - 1; i >= 0; i--)
            {
                ulong parent = flatTree[i].ParentId;
                long size = flatTree[i].Size;

                if (parent > 0 && parent < maxRecords && parent != (ulong)i)
                {
                    flatTree[parent].Size += size;
                }
            }

            sw.Stop();

            // ==========================================================
            // STEP 5: Print Complete Performance Stats
            // ==========================================================
            double totalDriveGb = flatTree[5].Size / (1024.0 * 1024.0 * 1024.0);
            ReboundLogger.WriteToLog("Success", $"Indexed {maxRecords:N0} records in {sw.ElapsedMilliseconds} ms!", LogMessageSeverity.Warning);
            ReboundLogger.WriteToLog("Verified", $"Total tracked size of C:\\ is {totalDriveGb:N2} GB", LogMessageSeverity.Warning);
        }
        finally
        {
            NativeMemory.Free(flatTree);
        }
    }*/

    private async void CheckBox_Checked(object sender, RoutedEventArgs e)
    {
        await Task.Yield();

        var selectedItems = 0;
        foreach (var item in ViewModel.CleanItems)
        {
            if (item.IsChecked)
                selectedItems++;
        }
        var totalItems = ViewModel.CleanItems.Count; // Store the count in a variable
        switch (selectedItems)
        {
            case 0:
                ViewModel.IsEverythingSelected = false;
                break;
            case var count when count == totalItems: // Use a pattern matching case
                ViewModel.IsEverythingSelected = true;
                break;
            default:
                ViewModel.IsEverythingSelected = null;
                break;
        }
    }

    private bool _forcedTop;

    private void NavigationView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var nav = (NavigationView)sender;

        if (e.NewSize.Width < 760)
        {
            TitleBarControl.IsPaneToggleButtonVisible = false;
            ViewModel.CompactLayout = true;
            if (!_forcedTop)
            {
                nav.PaneDisplayMode = NavigationViewPaneDisplayMode.Top;
                _forcedTop = true;
            }
        }
        else
        {
            TitleBarControl.IsPaneToggleButtonVisible = true;
            ViewModel.CompactLayout = false;
            if (_forcedTop)
            {
                nav.PaneDisplayMode = NavigationViewPaneDisplayMode.Auto;
                _forcedTop = false;
            }
        }
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args)
    {
        NavView.IsPaneOpen = !NavView.IsPaneOpen;
    }

    private async void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        switch (args.InvokedItemContainer?.Tag)
        {
            case "DeleteShadowCopies":
                {
                    var dialog = new ContentDialog
                    {
                        Title = "Delete Shadow Copies",
                        Content = "Are you sure you want to delete all shadow copies? This action cannot be undone.",
                        PrimaryButtonText = "Delete",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = XamlRoot
                    };
                    var result = await dialog.ShowAsync();
                    if (result == ContentDialogResult.Primary)
                    {
                        try
                        {
                            using var proc = Process.Start(new ProcessStartInfo
                            {
                                FileName = "vssadmin.exe",
                                Arguments = "delete shadows /all /quiet",
                                UseShellExecute = true,
                                Verb = "runas"
                            });
                        }
                        catch (Win32Exception)
                        {
                            // User canceled UAC or elevation failed
                        }
                    }
                    break;
                }
            case "ProgramsAndFeatures":
                {
                    await Launcher.LaunchUriAsync(new("ms-settings:appsfeatures"));
                    break;
                }
            case "StorageSense":
                {
                    await Launcher.LaunchUriAsync(new("ms-settings:storagesense"));
                    break;
                }
            case "DiskManagement":
                {
                    try
                    {
                        using var proc = Process.Start(new ProcessStartInfo()
                        {
                            FileName = "diskmgmt.msc",
                            UseShellExecute = true
                        });
                    }
                    catch { }
                    break;
                }
            case "OptimizeDrives":
                {
                    try
                    {
                        using var proc = Process.Start(new ProcessStartInfo()
                        {
                            FileName = "dfrgui.exe",
                            UseShellExecute = true
                        });
                    }
                    catch { }
                    break;
                }
        }
    }

    [RelayCommand]
    public async Task RelaunchAsAdminAsync()
    {
        try
        {
            App.SingleInstanceAppService.Relaunch(new InstanceRelaunchOptions
            {
                Elevated = true,
                ShutdownCurrent = true,
                ForceNewInstance = true
            });
        }
        catch (Exception ex)
        {
            await DispatcherQueue.EnqueueAsync(async () =>
            {
                var cd = new ContentDialog()
                {
                    Title = "Rebound Disk Cleanup",
                    Content = 
                        ex is Win32Exception { NativeErrorCode: 1223 } ? $"Couldn't launch Rebound Disk Cleanup as administrator.\n\nThe operation was canceled by the user."
                        : $"Couldn't launch Rebound Disk Cleanup as administrator.\n\n{ex.Message}",
                    CloseButtonText = "Ok",
                    XamlRoot = XamlRoot
                };
                await cd.ShowAsync();
            }).ConfigureAwait(false);
        }
    }
}