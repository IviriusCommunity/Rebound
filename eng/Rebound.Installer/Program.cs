// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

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
    private static HWND _dialogHandle;
    private static int _progress;
    private static bool _installationFinished;

    private static async Task<int> Main(string[] args)
    {
        // Elevate only certificate trust; App Installer remains in the requesting user's session.
        if (args is ["--trust-certificate"])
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
                Debug.WriteLine(ex);
                return 1;
            }
        }

        Task installationTask = Task.Run(async () =>
        {
            try { await InstallAsync(); }
            finally
            {
                Volatile.Write(ref _installationFinished, true);
                CloseProgressDialog();
            }
        });

        try
        {
            ShowTaskDialog(
                "Rebound Installer",
                "Preparing installation",
                "Rebound Hub is being extracted and prepared for installation. App Installer will open automatically once preparation is complete.");

            await installationTask;

            return 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            ShowTaskDialog("Rebound Installer", "Installation could not be prepared", ex.Message, showProgress: false);
            return 1;
        }
    }

    private static async Task InstallAsync()
    {
        var assembly = Assembly.GetExecutingAssembly();

        var bundlePath = Path.Combine(
            Path.GetTempPath(),
            $"Rebound.Hub.{Guid.NewGuid():N}.msixbundle");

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

            byte[] buffer = new byte[1024 * 1024];

            int bytesRead;

            while ((bytesRead = await source.ReadAsync(buffer)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, bytesRead));

                copiedBytes += bytesRead;

                int progress = (int)(copiedBytes * 100 / totalBytes);

                Volatile.Write(ref _progress, progress);

                if (_dialogHandle != default)
                {
                    PInvoke.PostMessage(
                        _dialogHandle,
                        (uint)TASKDIALOG_MESSAGES.TDM_SET_PROGRESS_BAR_POS,
                        (WPARAM)(uint)progress,
                        default);
                }
            }
        }

        await TrustCertificateAsync();

        // Launch App Installer
        Process.Start(new ProcessStartInfo
        {
            FileName = bundlePath,
            UseShellExecute = true
        });

        Volatile.Write(ref _progress, 100);

    }

    private static X509Certificate2 LoadCertificate()
    {
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("Rebound.Installer.Rebound.Hub.cer")
            ?? throw new InvalidOperationException("Certificate resource not found.");
        using var memory = new MemoryStream();
        source.CopyTo(memory);
        return X509CertificateLoader.LoadCertificate(memory.ToArray());
    }

    private static async Task TrustCertificateAsync()
    {
        using var certificate = LoadCertificate();
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        if (store.Certificates.Contains(certificate)) { return; }

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Installer path not found."),
            Arguments = "--trust-certificate",
            UseShellExecute = true,
            Verb = "runas"
        }) ?? throw new InvalidOperationException("Certificate installation could not be started.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("The Hub certificate could not be trusted. Run the installer again and allow administrator access.");
        }
    }

    private static void CloseProgressDialog()
    {
        if (_dialogHandle != default)
        {
            PInvoke.PostMessage(_dialogHandle, (uint)TASKDIALOG_MESSAGES.TDM_CLICK_BUTTON, (WPARAM)1, default);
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

                dwCommonButtons =
                    TASKDIALOG_COMMON_BUTTON_FLAGS.TDCBF_OK_BUTTON,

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
        if ((TASKDIALOG_NOTIFICATIONS)notification == TASKDIALOG_NOTIFICATIONS.TDN_DESTROYED)
        {
            _dialogHandle = default;
        }
        if ((TASKDIALOG_NOTIFICATIONS)notification ==
            TASKDIALOG_NOTIFICATIONS.TDN_CREATED)
        {
            _dialogHandle = hwnd;

            PInvoke.SendMessage(
                hwnd,
                (uint)TASKDIALOG_MESSAGES.TDM_SET_PROGRESS_BAR_RANGE,
                default,
                (LPARAM)0x00640000);

            PInvoke.SendMessage(
                hwnd,
                (uint)TASKDIALOG_MESSAGES.TDM_SET_PROGRESS_BAR_POS,
                default,
                default);

            if (Volatile.Read(ref _installationFinished)) { CloseProgressDialog(); }
        }

        return new(0);
    }
}
