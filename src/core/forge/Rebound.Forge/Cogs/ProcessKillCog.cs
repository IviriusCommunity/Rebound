// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core;
using System.Diagnostics;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Forge.Cogs;

/// <summary>
/// Specifies when a process should be terminated in relation to an operation.
/// </summary>
public enum ProcessKillOn
{
    /// <summary>
    /// Kill the processes on <see cref="ProcessKillCog.ApplyAsync(CancellationToken)"/>.
    /// </summary>
    Apply,
    /// <summary>
    /// Kill the processes on <see cref="ProcessKillCog.RemoveAsync(CancellationToken)"/>.
    /// </summary>
    Remove,
    /// <summary>
    /// Kill the processes on both <see cref="ProcessKillCog.ApplyAsync(CancellationToken)"/>
    /// and <see cref="ProcessKillCog.RemoveAsync(CancellationToken)"/>.
    /// </summary>
    Both
}

/// <summary>
/// Represents a cog that terminates a running process with a specified executable name.
/// </summary>
/// <remarks>
/// <para>
/// When this cog is <see cref="ApplyAsync"/> or <see cref="RemoveAsync"/> is called,
/// it attempts to locate and terminate all instances of the process specified by
/// <see cref="ProcessName"/>.
/// </para>
/// </remarks>
public class ProcessKillCog : IConfirmationPromptCog
{
    /// <inheritdoc/>
    public required string CogName { get; set; }

    /// <inheritdoc/>
    public required Guid CogId { get; set; }

    /// <inheritdoc/>
    public string CogDescription { get => $"Terminate process {ProcessName}."; }

    /// <inheritdoc/>
    public required bool RequiresElevation { get; set; }

    /// <summary>
    /// The display process name without the ".exe" extension. Example: "Rebound Shell".
    /// </summary>
    public required string ProcessName { get; set; }

    /// <summary>
    /// Gets or sets whether the operation requires explicit user consent or not.
    /// </summary>
    public bool RequiresUserConfirmation { get; set; } = true;

    /// <summary>
    /// Gets or sets when the task is supposed to run.
    /// </summary>
    public ProcessKillOn KillOn { get; set; } = ProcessKillOn.Both;

    /// <summary>
    /// Raised when the cog needs user confirmation to proceed with killing the process. The event args
    /// provide a <see cref="TaskCompletionSource{Boolean}"/> that the UI can use to signal the user's decision.
    /// </summary>
    public event EventHandler<ConfirmationPromptEventArgs>? OnConfirmationRequested;

    /// <returns>
    /// Error text "USER_ABORTED" if the user declined to kill the process, "OPERATION_CANCELLED" if the user manually stops the operation, or "FAILED_TO_KILL_TASK" if an error occurred while trying to kill the process.
    /// </returns>
    /// <inheritdoc/>
    public async Task<CogOperationResult> ApplyAsync(CancellationToken cancellationToken = default)
    { 
        if (KillOn is ProcessKillOn.Apply or ProcessKillOn.Both)
            return await KillProcess(cancellationToken).ConfigureAwait(false);
        else
            return new CogOperationResult(true, null, true);
    }

    /// <returns>
    /// Error text "USER_ABORTED" if the user declined to kill the process, "OPERATION_CANCELLED" if the user manually stops the operation, or "FAILED_TO_KILL_TASK" if an error occurred while trying to kill the process.
    /// </returns>
    /// <inheritdoc/>
    public async Task<CogOperationResult> RemoveAsync(CancellationToken cancellationToken = default)
    {
        if (KillOn is ProcessKillOn.Remove or ProcessKillOn.Both)
            return await KillProcess(cancellationToken).ConfigureAwait(false);
        else
            return new CogOperationResult(true, null, true);
    }

    /// <returns>
    /// Always ignorable, since the cog's effect is immediate and doesn't have a persistent state to check against.
    /// </returns>
    /// <inheritdoc/>
    public Task<CogStatus> GetStatusAsync()
        => Task.FromResult(new CogStatus(CogState.Ignorable));

    private async Task<CogOperationResult> KillProcess(CancellationToken cancellationToken = default)
    {
        int currentPid = Environment.ProcessId;
        bool targetExists = false;

        var firstIterationProcesses = Process.GetProcessesByName(ProcessName);
        try
        {
            foreach (var process in firstIterationProcesses)
            {
                if (process.Id == currentPid)
                    continue;

                ReboundLogger.WriteToLog(
                    "ProcessKillCog KillProcess",
                    $"Found process {process.ProcessName} (PID {process.Id})");
                targetExists = true;
                break;
            }
        }
        finally
        {
            foreach (var process in firstIterationProcesses)
                process.Dispose();
        }

        if (!targetExists)
        {
            ReboundLogger.WriteToLog(
                "ProcessKillCog KillProcess",
                $"No processes named {ProcessName} found, skipping kill operation");
            return new CogOperationResult(true, null, true);
        }

        bool confirmed;

        // Only await confirmation when a UI handler is actually subscribed to avoid deadlocking headless repair/rollback.
        if (RequiresUserConfirmation && OnConfirmationRequested is { } confirmationHandler)
        {
            var args = new ConfirmationPromptEventArgs();
            confirmationHandler.Invoke(this, args);

            try
            {
                confirmed = await args.UserResponse.Task
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new CogOperationResult(false, "OPERATION_CANCELLED", false);
            }
        }
        else
        {
            confirmed = true;
        }

        if (!confirmed)
            return new CogOperationResult(false, "USER_ABORTED", false);

        bool allKilled = true;
        var secondIterationProcesses = Process.GetProcessesByName(ProcessName);
        try
        {
            foreach (var process in secondIterationProcesses)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new CogOperationResult(false, "OPERATION_CANCELLED", false);

                if (process.Id == currentPid)
                    continue;

                ReboundLogger.WriteToLog(
                    "ProcessKillCog KillProcess",
                    $"Killing process {process.ProcessName} (PID {process.Id})");
                try
                {
                    process.Kill();
                }
                catch (Exception ex)
                {
                    allKilled = false;
                    ReboundLogger.WriteToLog(
                        "ProcessKillCog KillProcess",
                        $"Failed to kill process {process.ProcessName} (PID {process.Id}): {ex.Message}",
                        LogMessageSeverity.Error,
                        ex);
                }
            }
        }
        finally
        {
            foreach (var process in secondIterationProcesses)
                process.Dispose();
        }

        if (!allKilled)
            return new CogOperationResult(false, "FAILED_TO_KILL_TASK", false);

        // Give the system time to release file locks
        await Task.Delay(500, cancellationToken).ConfigureAwait(false);

        return new CogOperationResult(true, null, true);
    }
}