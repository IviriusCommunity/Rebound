// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core;
using Rebound.Core.Native.Wrappers;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.TaskScheduler;

#pragma warning disable CA1031 // Do not catch general exception types
#pragma warning disable CS0436 // Type conflicts with imported type

namespace Rebound.Forge.Cogs;

/// <summary>
/// Cog responsible for managing a task folder within the Windows Task Scheduler.
/// </summary>
public class TaskFolderCog : ICog
{
    /// <inheritdoc/>
    public required string CogName { get; set; }

    /// <inheritdoc/>
    public required Guid CogId { get; set; }

    /// <inheritdoc/>
    public string CogDescription { get => $"Manage task folder '{TaskFolderName}'."; }

    /// <summary>
    /// Task Scheduler APIs always require elevation.
    /// </summary>
    public bool RequiresElevation => true;

    /// <summary>
    /// Gets or sets the name of the task folder to be managed.
    /// </summary>
    public required string TaskFolderName { get; set; }

    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);

    /// <inheritdoc/>
    public unsafe Task<CogOperationResult> ApplyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            HRESULT hr;

            using var pszRoot = new StringPtr("\\", NativeStringEncoding.BStr);
            using var pszFolder = new StringPtr(TaskFolderName, NativeStringEncoding.BStr);

            ReboundLogger.WriteToLog(
                "TaskFolderCog Apply",
                "Apply started for TaskFolderCog with folder name: " + TaskFolderName);

            var clsid = Guid.Parse("0F87369F-A4E5-4CFC-BD3E-73E6154572DD");

            hr = PInvoke.CoCreateInstance(
                in clsid,
                null,
                CLSCTX.CLSCTX_INPROC_SERVER,
                out ITaskService* rawService);

            if (hr.Failed || rawService is null)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Apply",
                    $"Failed to create ITaskService. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "TASK_SERVICE_NOT_CREATED", false, false));
            }

            using ComPtr<ITaskService> service = default;
            service.Attach(rawService);

            hr = service.Get()->Connect(new(), new(), new(), new());
            if (hr.Failed)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Apply",
                    $"Failed to connect to Task Scheduler. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "TASK_SERVICE_CONNECT_FAILED", false, false));
            }

            ReboundLogger.WriteToLog(
                "TaskFolderCog Apply",
                "Connected to Task Scheduler successfully.");

            using ComPtr<ITaskFolder> rootFolder = default;
            hr = service.Get()->GetFolder(new BSTR(pszRoot.GetChars()), rootFolder.GetAddressOf());
            if (hr.Failed || rootFolder.Get() is null)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Apply",
                    $"Failed to get root folder. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "NO_ROOT_FOLDER", false, false));
            }

            using ComPtr<ITaskFolder> reboundFolder = default;
            hr = service.Get()->GetFolder(new BSTR(pszFolder.GetChars()), reboundFolder.GetAddressOf());
            if (hr.Failed || reboundFolder.Get() is null)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Apply",
                    "Task folder not found, attempting to create it.");
                hr = rootFolder.Get()->CreateFolder(new BSTR(pszFolder.GetChars()), new(), reboundFolder.GetAddressOf());
                if (hr.Failed)
                {
                    ReboundLogger.WriteToLog(
                        "TaskFolderCog Apply",
                        $"Failed to create task folder. HRESULT=0x{hr.Value:X}",
                        LogMessageSeverity.Error);
                    return Task.FromResult(new CogOperationResult(false, "FOLDER_NOT_CREATED", false, false));
                }
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Apply",
                    "Successfully created task folder.");
            }

            return Task.FromResult(new CogOperationResult(true, null, true));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "TaskFolderCog Apply",
                "ApplyAsync failed with exception.",
                LogMessageSeverity.Error,
                ex);

            return Task.FromResult(new CogOperationResult(false, "EXCEPTION", false));
        }
    }

    /// <inheritdoc/>
    public unsafe Task<CogOperationResult> RemoveAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            HRESULT hr;

            using var pszRoot = new StringPtr("\\", NativeStringEncoding.BStr);
            using var pszFolder = new StringPtr(TaskFolderName, NativeStringEncoding.BStr);

            ReboundLogger.WriteToLog(
                "TaskFolderCog Remove",
                "Remove started for TaskFolderCog with folder name: " + TaskFolderName);

            var clsid = Guid.Parse("0F87369F-A4E5-4CFC-BD3E-73E6154572DD");

            hr = PInvoke.CoCreateInstance(
                in clsid,
                null,
                CLSCTX.CLSCTX_INPROC_SERVER,
                out ITaskService* rawService);

            if (hr.Failed || rawService is null)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Remove",
                    $"Failed to create ITaskService. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "TASK_SERVICE_NOT_CREATED", false, false));
            }

            using ComPtr<ITaskService> service = default;
            service.Attach(rawService);

            hr = service.Get()->Connect(new(), new(), new(), new());
            if (hr.Failed)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Remove",
                    $"Failed to connect to Task Scheduler. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "TASK_SERVICE_CONNECT_FAILED", false, false));
            }
            
            ReboundLogger.WriteToLog(
                "TaskFolderCog Remove",
                "Connected to Task Scheduler.");

            using ComPtr<ITaskFolder> rootFolder = default;
            hr = service.Get()->GetFolder(new BSTR(pszRoot.GetChars()), rootFolder.GetAddressOf());
            if (hr.Failed || rootFolder.Get() is null)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Remove",
                    $"Failed to get root folder. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogOperationResult(false, "ROOT_FOLDER_NOT_FOUND", false, false));
            }

            using ComPtr<ITaskFolder> reboundFolder = default;
            hr = service.Get()->GetFolder(new BSTR(pszFolder.GetChars()), reboundFolder.GetAddressOf());
            if (hr.Failed || reboundFolder.Get() is null)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Remove",
                    "Task folder not found, nothing to remove.",
                    LogMessageSeverity.Warning);
            }
            else
            {
                hr = rootFolder.Get()->DeleteFolder(new BSTR(pszFolder.GetChars()), 0);
                if (hr.Failed && hr.Value is not (HResultFileNotFound or HResultPathNotFound))
                {
                    ReboundLogger.WriteToLog(
                        "TaskFolderCog Remove",
                        $"Failed to remove task folder. HRESULT=0x{hr.Value:X}",
                        LogMessageSeverity.Error);
                    return Task.FromResult(new CogOperationResult(false, "FOLDER_DELETE_FAILED", false, false));
                }
                ReboundLogger.WriteToLog(
                    "TaskFolderCog Remove",
                    "Task folder removed.");
            }

            return Task.FromResult(new CogOperationResult(true, null, true));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "TaskFolderCog Remove",
                "RemoveAsync failed with exception.",
                LogMessageSeverity.Error,
                ex);

            return Task.FromResult(new CogOperationResult(false, "EXCEPTION", false));
        }
    }

    /// <inheritdoc/>
    public unsafe Task<CogStatus> GetStatusAsync()
    {
        try
        {
            HRESULT hr;

            using var pszFolder = new StringPtr(TaskFolderName, NativeStringEncoding.BStr);

            ReboundLogger.WriteToLog(
                "TaskFolderCog GetStatus",
                "GetStatus started for TaskFolderCog with folder name: " + TaskFolderName);

            var clsid = Guid.Parse("0F87369F-A4E5-4CFC-BD3E-73E6154572DD");

            hr = PInvoke.CoCreateInstance(
                in clsid,
                null,
                CLSCTX.CLSCTX_INPROC_SERVER,
                out ITaskService* rawService);

            if (hr.Failed || rawService is null)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog GetStatus",
                    $"Failed to create ITaskService. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogStatus(CogState.Unknown, "Could not create Task Service instance."));
            }

            using ComPtr<ITaskService> service = default;
            service.Attach(rawService);

            hr = service.Get()->Connect(new(), new(), new(), new());
            if (hr.Failed)
            {
                ReboundLogger.WriteToLog(
                    "TaskFolderCog GetStatus",
                    $"Failed to connect to Task Scheduler. HRESULT=0x{hr.Value:X}",
                    LogMessageSeverity.Error);
                return Task.FromResult(new CogStatus(CogState.Unknown, "Could not connect to Task Scheduler."));
            }

            ReboundLogger.WriteToLog(
                "TaskFolderCog GetStatus",
                "Connected to Task Scheduler.");

            using ComPtr<ITaskFolder> reboundFolder = default;
            hr = service.Get()->GetFolder(new BSTR(pszFolder.GetChars()), reboundFolder.GetAddressOf());
            if (hr.Failed || reboundFolder.Get() is null)
            {
                if (hr.Value is HResultFileNotFound or HResultPathNotFound)
                    return Task.FromResult(new CogStatus(CogState.NotInstalled, "Task folder not found."));

                return Task.FromResult(new CogStatus(CogState.Unknown, $"Failed to query task folder (0x{hr.Value:X})."));
            }

            return Task.FromResult(new CogStatus(CogState.Installed, "Task folder found."));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "TaskFolderCog GetStatus",
                "GetStatusAsync failed with exception.",
                LogMessageSeverity.Error,
                ex);
            return Task.FromResult(new CogStatus(CogState.Unknown, "An error occurred while getting task folder status."));
        }
    }
}