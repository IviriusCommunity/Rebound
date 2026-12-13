// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Controls;

namespace Rebound.Installer;

internal static class Program
{
    private const uint CancelButtonId = 2; // IDCANCEL
    private const int ErrorCancelled = 1223;
    private const int ErrorNoAssociation = 1155;

    private static readonly object _dialogLock = new();
    private static HWND _dialogHandle;
    private static int _progress;
    private static bool _installationFinished;
    private static CancellationTokenSource? _installCts;

    [STAThread]
    private static int Main(string[] args)
    {
        // Elevate only certificate trust; App Installer remains in the requesting user's session.
        if (args.Length >= 1 && args[0] == "--trust-certificate")
        {
            try
            {
                using var certificate = LoadCertificate();
                using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadWrite);
                store.Add(certificate);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                if (args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1]))
                {
                    TryWriteCertErrorFile(args[1], ex.Message);
                }
                return 1;
            }
        }

        CleanupStaleTempBundles();

        using var cts = new CancellationTokenSource();
        lock (_dialogLock)
        {
            _installCts = cts;
            _installationFinished = false;
            _progress = 0;
            _dialogHandle = default;
        }

        Exception? installationError = null;
        Task installationTask = Task.Run(async () =>
        {
            try
            {
                await InstallAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                installationError = ex;
            }
            finally
            {
                MarkFinishedAndCloseDialog();
            }
        });

        try
        {
            ShowTaskDialog(
                "Rebound Installer",
                "Preparing installation",
                "Rebound Hub is being extracted and prepared for installation. App Installer will open automatically once preparation is complete.",
                showProgress: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            installationError ??= ex;
        }
        finally
        {
            // If the user closed or canceled the dialog early, abort extraction/UAC/launch immediately.
            RequestCancelIfNotFinished();
            installationTask.GetAwaiter().GetResult();

            lock (_dialogLock)
            {
                _installCts = null;
            }
        }

        if (installationError is not null)
        {
            Console.Error.WriteLine(installationError);
            ShowTaskDialog(
                "Rebound Installer",
                "Installation could not be prepared",
                installationError.Message,
                showProgress: false);
            return 1;
        }

        return cts.IsCancellationRequested ? 1 : 0;
    }

    private static async Task InstallAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var assembly = Assembly.GetExecutingAssembly();

        var bundlePath = Path.Combine(
            Path.GetTempPath(),
            $"Rebound.Hub.{Guid.NewGuid():N}.msixbundle");

        bool launched = false;
        try
        {
            await using (var source = assembly.GetManifestResourceStream(
                "Rebound.Installer.Rebound.Hub.msixbundle")
                ?? throw new InvalidOperationException("MSIX bundle resource not found."))
            await using (var destination = new FileStream(
                bundlePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                long totalBytes = source.Length;
                long copiedBytes = 0;
                int lastReportedProgress = -1;

                byte[] buffer = new byte[1024 * 1024];

                int bytesRead;

                while ((bytesRead = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);

                    copiedBytes += bytesRead;

                    int progress = totalBytes > 0
                        ? (int)Math.Clamp(copiedBytes * 100 / totalBytes, 0, 100)
                        : 0;

                    if (progress != lastReportedProgress)
                    {
                        lastReportedProgress = progress;
                        UpdateProgress(progress);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            await TrustCertificateAsync(cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // Launch App Installer
            try
            {
                using var launchedProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = bundlePath,
                    UseShellExecute = true
                });
                launched = true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorNoAssociation)
            {
                throw new InvalidOperationException(
                    "Windows App Installer is not installed or no application is associated with .msixbundle files. Install App Installer from the Microsoft Store and run the installer again.",
                    ex);
            }

            UpdateProgress(100);
        }
        finally
        {
            if (!launched)
            {
                TryDeleteFile(bundlePath);
            }
        }
    }

    private static X509Certificate2 LoadCertificate()
    {
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("Rebound.Installer.Rebound.Hub.cer")
            ?? throw new InvalidOperationException("Certificate resource not found.");
        using var memory = new MemoryStream();
        source.CopyTo(memory);
        return X509CertificateLoader.LoadCertificate(memory.ToArray());
    }

    private static async Task TrustCertificateAsync(CancellationToken cancellationToken)
    {
        using var certificate = LoadCertificate();
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        if (store.Certificates.Contains(certificate)) { return; }

        cancellationToken.ThrowIfCancellationRequested();

        var errorFilePath = Path.Combine(
            Path.GetFullPath(Path.GetTempPath()),
            $"Rebound.Installer.cert.{Guid.NewGuid():N}.txt");

        try
        {
            Process? process;
            try
            {
                process = Process.Start(new ProcessStartInfo
                {
                    FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Installer path not found."),
                    Arguments = $"--trust-certificate \"{errorFilePath}\"",
                    UseShellExecute = true,
                    Verb = "runas"
                });
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                throw new InvalidOperationException(
                    "Administrator approval was canceled. Run the installer again and allow administrator access to trust the Hub certificate.",
                    ex);
            }

            using (process ?? throw new InvalidOperationException("Certificate installation could not be started."))
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    string? details = null;
                    if (File.Exists(errorFilePath))
                    {
                        try
                        {
                            details = File.ReadAllText(errorFilePath).Trim();
                        }
                        catch
                        {
                        }
                    }

                    var message = string.IsNullOrWhiteSpace(details)
                        ? "The Hub certificate could not be trusted. Run the installer again and allow administrator access."
                        : $"The Hub certificate could not be trusted: {details}";
                    throw new InvalidOperationException(message);
                }
            }
        }
        finally
        {
            TryDeleteFile(errorFilePath);
        }
    }

    private static void TryWriteCertErrorFile(string candidatePath, string message)
    {
        const string prefix = "Rebound.Installer.cert.";
        const string suffix = ".txt";

        try
        {
            if (!Path.IsPathFullyQualified(candidatePath))
                return;

            var tempDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var fullPath = Path.GetFullPath(candidatePath);

            if (!string.Equals(fullPath, candidatePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(fullPath), tempDir, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var fileName = Path.GetFileName(fullPath);
            if (fileName.Length != prefix.Length + 32 + suffix.Length ||
                !fileName.StartsWith(prefix, StringComparison.Ordinal) ||
                !fileName.EndsWith(suffix, StringComparison.Ordinal))
            {
                return;
            }

            foreach (var ch in fileName.AsSpan(prefix.Length, 32))
            {
                if (!char.IsAsciiHexDigit(ch))
                    return;
            }

            if ((File.GetAttributes(tempDir) & FileAttributes.ReparsePoint) != 0)
                return;

            try
            {
                if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                    return;

                return;
            }
            catch (FileNotFoundException)
            {
            }

            using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream);
            writer.Write(message);
        }
        catch
        {
        }
    }

    private static void CleanupStaleTempBundles()
    {
        var cutoffUtc = DateTime.UtcNow.AddMinutes(-15);
        var tempPath = Path.GetTempPath();

        CleanupStaleTempFiles(tempPath, "Rebound.Hub.*.msixbundle", cutoffUtc);
        CleanupStaleTempFiles(tempPath, "Rebound.Installer.cert.*.txt", cutoffUtc);
    }

    private static void CleanupStaleTempFiles(string tempPath, string searchPattern, DateTime cutoffUtc)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(tempPath, searchPattern))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                        TryDeleteFile(file);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static void UpdateProgress(int progress)
    {
        HWND hwnd;
        lock (_dialogLock)
        {
            _progress = progress;
            hwnd = _dialogHandle;
        }

        if (hwnd != default)
        {
            PInvoke.PostMessage(
                hwnd,
                (uint)TASKDIALOG_MESSAGES.TDM_SET_PROGRESS_BAR_POS,
                (WPARAM)(uint)progress,
                default);
        }
    }

    private static void MarkFinishedAndCloseDialog()
    {
        HWND hwnd;
        lock (_dialogLock)
        {
            _installationFinished = true;
            hwnd = _dialogHandle;
        }

        if (hwnd != default)
        {
            PInvoke.PostMessage(hwnd, (uint)TASKDIALOG_MESSAGES.TDM_CLICK_BUTTON, (WPARAM)CancelButtonId, default);
        }
    }

    private static void RequestCancelIfNotFinished()
    {
        CancellationTokenSource? ctsToCancel = null;
        lock (_dialogLock)
        {
            if (!_installationFinished)
                ctsToCancel = _installCts;
        }

        try
        {
            ctsToCancel?.Cancel();
        }
        catch (Exception)
        {
        }
    }

    private static unsafe void ShowTaskDialog(string title, string instruction, string content, bool showProgress = true)
    {
        fixed (char* pTitle = title)
        fixed (char* pInstruction = instruction)
        fixed (char* pContent = content)
        {
            var config = new TASKDIALOGCONFIG
            {
                cbSize = (uint)sizeof(TASKDIALOGCONFIG),
                pszWindowTitle = new PCWSTR(pTitle),
                pszMainInstruction = new PCWSTR(pInstruction),
                pszContent = new PCWSTR(pContent),

                dwFlags =
                    showProgress ? TASKDIALOG_FLAGS.TDF_SHOW_PROGRESS_BAR : 0,

                dwCommonButtons = showProgress
                    ? TASKDIALOG_COMMON_BUTTON_FLAGS.TDCBF_CANCEL_BUTTON
                    : TASKDIALOG_COMMON_BUTTON_FLAGS.TDCBF_OK_BUTTON,

                pfCallback = showProgress ? &TaskDialogCallback : null
            };

            int button = 0;

            HRESULT result = PInvoke.TaskDialogIndirect(
                &config,
                &button,
                null,
                null);

            result.ThrowOnFailure();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT TaskDialogCallback(HWND hwnd, uint notification, WPARAM wParam, LPARAM lParam, nint refData)
    {
        try
        {
            var kind = (TASKDIALOG_NOTIFICATIONS)notification;

            if (kind == TASKDIALOG_NOTIFICATIONS.TDN_CREATED)
            {
                bool shouldClose;
                int currentProgress;
                lock (_dialogLock)
                {
                    _dialogHandle = hwnd;
                    shouldClose = _installationFinished;
                    currentProgress = _progress;
                }

                PInvoke.SendMessage(
                    hwnd,
                    (uint)TASKDIALOG_MESSAGES.TDM_SET_PROGRESS_BAR_RANGE,
                    default,
                    (LPARAM)0x00640000);

                PInvoke.SendMessage(
                    hwnd,
                    (uint)TASKDIALOG_MESSAGES.TDM_SET_PROGRESS_BAR_POS,
                    (WPARAM)(uint)currentProgress,
                    default);

                if (shouldClose)
                {
                    PInvoke.PostMessage(hwnd, (uint)TASKDIALOG_MESSAGES.TDM_CLICK_BUTTON, (WPARAM)CancelButtonId, default);
                }
            }
            else if (kind == TASKDIALOG_NOTIFICATIONS.TDN_BUTTON_CLICKED)
            {
                RequestCancelIfNotFinished();
            }
            else if (kind == TASKDIALOG_NOTIFICATIONS.TDN_DESTROYED)
            {
                lock (_dialogLock)
                {
                    _dialogHandle = default;
                }

                RequestCancelIfNotFinished();
            }

            return new(0);
        }
        catch
        {
            return new(0);
        }
    }
}
