// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.Core.Settings;
using System.Diagnostics;
using System.Globalization;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Core;

/// <summary>
/// The severity of a log message.
/// </summary>
public enum LogMessageSeverity
{
    /// <summary>
    /// Minimum severity. Verbose status and debugging only. These are only saved if Rebound verbosity is enabled.
    /// </summary>
    Message,

    /// <summary>
    /// Everything that would require attention but is not fatal.
    /// </summary>
    Warning,

    /// <summary>
    /// Everything fatal for the mod or program in question.
    /// </summary>
    Error
}

public static class ReboundLogger
{
    private const long MaxLogFileBytes = 5 * 1024 * 1024;

    private static readonly string _processName = GetCurrentProcessName();

    private static readonly Lock _lock = new();

    private static bool _directoryEnsured;

    [ThreadStatic]
    private static bool _isWriting;

    private static string GetCurrentProcessName()
    {
        using var process = Process.GetCurrentProcess();
        return process.ProcessName;
    }

    /// <summary>
    /// Writes a log message to the Rebound log file. 
    /// </summary>
    /// <param name="actionType">
    /// The type of the action being logged. For example, "FolderCog Apply".
    /// </param>
    /// <param name="message">
    /// The message of the action being logged. For example, "Applied FolderCog.".
    /// </param>
    /// <param name="messageSeverity">
    /// The severity of the message.
    /// </param>
    /// <param name="ex">
    /// The exception, if any. Recommended to be used with <see cref="LogMessageSeverity.Error"/>.
    /// </param>
    /// <remarks>
    /// If the message severity is "Message" and Rebound verbosity is not enabled, the message will be ignored.
    /// </remarks>
    public static void WriteToLog(string actionType, string message, LogMessageSeverity messageSeverity = LogMessageSeverity.Message, Exception? ex = null)
    {
        if (_isWriting)
            return;

        _isWriting = true;
        try
        {
            if (messageSeverity == LogMessageSeverity.Message && !SettingsManager.GetValue("Verbose", "rebound", false))
                return;

            var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var line = $"[{messageSeverity}] [{_processName}] [{actionType}] [{timestamp}] {message}";
            if (ex != null)
            {
                line += $" ***** {ex}";
            }

            lock (_lock)
            {
                try
                {
                    var logFile = Variables.ReboundLogFile;
                    var dir = Path.GetDirectoryName(logFile);
                    if (!_directoryEnsured && !string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                        _directoryEnsured = true;
                    }

                    RotateIfNeeded(logFile);

                    try
                    {
                        File.AppendAllText(logFile, line + System.Environment.NewLine);
                    }
                    catch (DirectoryNotFoundException) when (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                        _directoryEnsured = true;
                        File.AppendAllText(logFile, line + System.Environment.NewLine);
                    }
                }
                catch (IOException ioEx)
                {
                    Debug.WriteLine("ReboundLogger IO error: " + ioEx);
                }
            }
        }
        catch (Exception outerEx)
        {
            Debug.WriteLine("ReboundLogger: Logging failed: " + message + " - " + outerEx);
        }
        finally
        {
            _isWriting = false;
        }
    }

    private static void RotateIfNeeded(string logFile)
    {
        var info = new FileInfo(logFile);
        if (info.Exists && info.Length >= MaxLogFileBytes)
        {
            try
            {
                File.Move(logFile, logFile + ".old", overwrite: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}