// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;

using Windows.System;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Variant;
using Windows.Win32.UI.Shell;

using IServiceProvider = Windows.Win32.System.Com.IServiceProvider;

namespace Rebound.Forge.Launchers;

public class UriLauncher : ILauncher
{
    public required Uri Uri { get; set; }

    public bool UseShellDispatch { get; set; }

    /// <inheritdoc/>
    public async Task LaunchAsync()
    {
        ArgumentNullException.ThrowIfNull(Uri);

        if (!Uri.IsAbsoluteUri)
            throw new ArgumentException("URI must be absolute.", nameof(Uri));

        if (UseShellDispatch)
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                throw new InvalidOperationException(
                    "Explorer Shell activation requires an STA thread.");

            LaunchThroughExplorer(Uri);
            return;
        }

        bool launched = await Launcher.LaunchUriAsync(Uri);

        if (!launched)
            throw new InvalidOperationException(
                $"Failed to launch URI '{Uri}'.");
    }

    private static unsafe void LaunchThroughExplorer(Uri uri)
    {
        // Obtain the Shell Windows automation object.
        int hr = ShellWindows.CreateInstance(
            out IShellWindows* shellWindows);

        Marshal.ThrowExceptionForHR(hr);

        using ComPtr<IShellWindows> shellWindowsPtr =
            new(shellWindows);

        // FindWindowSW uses two VARIANT parameters.
        // VT_EMPTY is appropriate when locating the desktop.
        VARIANT location = default;
        location.vt = VARENUM.VT_EMPTY;

        VARIANT locationRoot = default;
        locationRoot.vt = VARENUM.VT_EMPTY;

        int hwnd = 0;

        using ComPtr<IDispatch> desktopDispatch = default;

        hr = shellWindowsPtr.Get()->FindWindowSW(
            &location,
            &locationRoot,
            ShellWindowTypeConstants.SWC_DESKTOP,
            &hwnd,
            ShellWindowFindWindowOptions.SWFO_NEEDDISPATCH,
            desktopDispatch.GetAddressOf());

        // S_FALSE means that no matching desktop window was found.
        if (hr == 1)
            throw new InvalidOperationException(
                "Could not locate the desktop Shell window.");

        Marshal.ThrowExceptionForHR(hr);

        // Obtain IServiceProvider from the desktop IDispatch.
        using ComPtr<IServiceProvider> serviceProvider = default;

        Guid iidServiceProvider = typeof(IServiceProvider).GUID;

        hr = desktopDispatch.Get()->QueryInterface(
            &iidServiceProvider,
            (void**)serviceProvider.GetAddressOf());

        Marshal.ThrowExceptionForHR(hr);

        // Obtain IShellBrowser through SID_STopLevelBrowser.
        using ComPtr<IShellBrowser> shellBrowser = default;

        Guid sidTopLevelBrowser = PInvoke.SID_STopLevelBrowser;
        Guid iidShellBrowser = typeof(IShellBrowser).GUID;

        hr = serviceProvider.Get()->QueryService(
            &sidTopLevelBrowser,
            &iidShellBrowser,
            (void**)shellBrowser.GetAddressOf());

        Marshal.ThrowExceptionForHR(hr);

        // Obtain the active desktop Shell view.
        using ComPtr<IShellView> shellView = default;

        hr = shellBrowser.Get()->QueryActiveShellView(
            shellView.GetAddressOf());

        Marshal.ThrowExceptionForHR(hr);

        // Obtain the desktop background's IDispatch.
        using ComPtr<IDispatch> backgroundDispatch = default;

        Guid iidDispatch = typeof(IDispatch).GUID;

        hr = shellView.Get()->GetItemObject(
            (uint)_SVGIO.SVGIO_BACKGROUND,
            &iidDispatch,
            (void**)backgroundDispatch.GetAddressOf());

        Marshal.ThrowExceptionForHR(hr);

        // Query IShellFolderViewDual.
        using ComPtr<IShellFolderViewDual> folderView = default;

        Guid iidFolderView = typeof(IShellFolderViewDual).GUID;

        hr = backgroundDispatch.Get()->QueryInterface(
            &iidFolderView,
            (void**)folderView.GetAddressOf());

        Marshal.ThrowExceptionForHR(hr);

        // Retrieve the Shell.Application object.
        using ComPtr<IDispatch> applicationDispatch = default;

        hr = folderView.Get()->get_Application(
            applicationDispatch.GetAddressOf());

        Marshal.ThrowExceptionForHR(hr);

        // Query IShellDispatch2.
        using ComPtr<IShellDispatch2> shellDispatch = default;

        Guid iidShellDispatch = typeof(IShellDispatch2).GUID;

        hr = applicationDispatch.Get()->QueryInterface(
            &iidShellDispatch,
            (void**)shellDispatch.GetAddressOf());

        Marshal.ThrowExceptionForHR(hr);

        // Execute the URI through Explorer.
        BSTR target = (BSTR)Marshal.StringToBSTR(uri.AbsoluteUri);

        try
        {
            VARIANT empty = default;

            hr = shellDispatch.Get()->ShellExecute(
                target,
                empty,
                empty,
                empty,
                empty);

            Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            Marshal.FreeBSTR(target);
        }
    }
}
