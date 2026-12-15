// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using TerraFX.Interop.Windows;

#pragma warning disable CA1724

namespace Rebound.Core.SystemInformation.Hardware;

public static class Display
{
    private const uint ENUM_CURRENT_SETTINGS = unchecked((uint)-1);

    /// <summary>
    /// Retrieves the current display resolution by querying the system's display settings.
    /// </summary>
    /// <returns>
    /// A <see cref="SIZE"/> structure containing the width (<see cref="SIZE.cx"/>) and height (<see cref="SIZE.cy"/>) of the current display resolution in pixels.
    /// If the display settings cannot be retrieved, a <see cref="SIZE"/> with both dimensions set to 0 is returned.
    /// </returns>
    public static unsafe SIZE GetDisplayResolution()
    {
        var dm = new DEVMODEW { dmSize = (ushort)sizeof(DEVMODEW) };
        if (TerraFX.Interop.Windows.Windows.EnumDisplaySettingsExW(null, ENUM_CURRENT_SETTINGS, &dm, 0x00000002))
            return new((int)dm.dmPelsWidth, (int)dm.dmPelsHeight);
        return new(0, 0);
    }

    /// <summary>
    /// Retrieves the current display refresh rate by querying the system's display settings.
    /// </summary>
    /// <returns>
    /// A uint representing the current display refresh rate in hertz (Hz). If the display settings cannot be retrieved, 0 is returned.
    /// </returns>
    public static unsafe uint GetDisplayRefreshRate()
    {
        var dm = new DEVMODEW { dmSize = (ushort)sizeof(DEVMODEW) };
        if (TerraFX.Interop.Windows.Windows.EnumDisplaySettingsExW(null, ENUM_CURRENT_SETTINGS, &dm, 0x00000002))
            return dm.dmDisplayFrequency;
        return 0;
    }

    /// <summary>
    /// Retrieves the current display color depth (bits per pixel) by querying the system's display settings.
    /// </summary>
    /// <returns>
    /// A uint representing the current display color depth in bits per pixel (e.g., 24, 32). 
    /// If the display settings cannot be retrieved, 0 is returned.
    /// </returns>
    public static unsafe uint GetDisplayBitsPerPixel()
    {
        var dm = new DEVMODEW { dmSize = (ushort)sizeof(DEVMODEW) };
        if (TerraFX.Interop.Windows.Windows.EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, &dm))
            return dm.dmBitsPerPel;
        return 0;
    }

    /// <summary>
    /// Retrieves the bounding rectangle of the display area that contains the specified window.
    /// </summary>
    /// <remarks>This method returns the full monitor area, not the work area. If the specified window is not
    /// associated with a display, the display area of the nearest monitor is returned.</remarks>
    /// <param name="hwnd">A handle to the window for which to retrieve the display area. If the window is minimized or not associated with
    /// a display, the nearest display area is used.</param>
    /// <returns>A <see cref="RECT"/> structure that specifies the coordinates of the display area containing the window.</returns>
    public static unsafe RECT GetDisplayArea(HWND hwnd)
    {
        var monitor = TerraFX.Interop.Windows.Windows.MonitorFromWindow(hwnd, MONITOR.MONITOR_DEFAULTTONEAREST);
        MONITORINFO monitorInfo = new() { cbSize = (uint)sizeof(MONITORINFO) };
        TerraFX.Interop.Windows.Windows.GetMonitorInfoW(monitor, &monitorInfo);
        return monitorInfo.rcMonitor;
    }

    /// <summary>
    /// Retrieves the work area rectangle of the display that contains the specified window.
    /// </summary>
    /// <remarks>The work area is the portion of the display not obscured by system taskbars or application
    /// desktop toolbars. This method is useful for positioning windows within the usable area of the screen.</remarks>
    /// <param name="hwnd">A handle to the window whose display work area is to be retrieved. If the window is not associated with a
    /// display, the nearest display is used.</param>
    /// <returns>A <see cref="RECT"/> structure that specifies the work area of the display containing the specified window. The
    /// work area excludes taskbars, docked windows, and other app bars.</returns>
    public static RECT GetDisplayWorkArea(HWND hwnd)
        => GetWorkArea(TerraFX.Interop.Windows.Windows.MonitorFromWindow(hwnd, MONITOR.MONITOR_DEFAULTTONEAREST));

    /// <summary>
    /// Retrieves the work area rectangle of the display nearest to the specified screen point.
    /// </summary>
    /// <param name="point">A point in screen coordinates.</param>
    /// <returns>The work area of that display, excluding taskbars and app bars, including auto-hide ones.</returns>
    public static RECT GetDisplayWorkAreaAtPoint(POINT point)
        => GetWorkArea(TerraFX.Interop.Windows.Windows.MonitorFromPoint(point, MONITOR.MONITOR_DEFAULTTONEAREST));

    private static unsafe RECT GetWorkArea(HMONITOR monitor)
    {
        MONITORINFO monitorInfo = new() { cbSize = (uint)sizeof(MONITORINFO) };
        TerraFX.Interop.Windows.Windows.GetMonitorInfoW(monitor, &monitorInfo);

        // Auto-hide bars (such as an auto-hide taskbar) don't shrink rcWork, but they cover it when revealed.
        var work = monitorInfo.rcWork;
        var screen = monitorInfo.rcMonitor;
        for (int edge = TerraFX.Interop.Windows.Windows.ABE_LEFT; edge <= TerraFX.Interop.Windows.Windows.ABE_BOTTOM; edge++)
        {
            APPBARDATA data = new() { cbSize = (uint)sizeof(APPBARDATA), uEdge = (uint)edge, rc = screen };
            var bar = (HWND)(void*)TerraFX.Interop.Windows.Windows.SHAppBarMessage((uint)ABM.ABM_GETAUTOHIDEBAREX, &data);

            RECT barRect;
            if (bar == HWND.NULL || !TerraFX.Interop.Windows.Windows.GetWindowRect(bar, &barRect))
                continue;

            switch (edge)
            {
                case TerraFX.Interop.Windows.Windows.ABE_LEFT:
                    work.left = Math.Max(work.left, screen.left + (barRect.right - barRect.left));
                    break;
                case TerraFX.Interop.Windows.Windows.ABE_TOP:
                    work.top = Math.Max(work.top, screen.top + (barRect.bottom - barRect.top));
                    break;
                case TerraFX.Interop.Windows.Windows.ABE_RIGHT:
                    work.right = Math.Min(work.right, screen.right - (barRect.right - barRect.left));
                    break;
                case TerraFX.Interop.Windows.Windows.ABE_BOTTOM:
                    work.bottom = Math.Min(work.bottom, screen.bottom - (barRect.bottom - barRect.top));
                    break;
            }
        }

        return work;
    }

    /// <summary>
    /// Calculates the DPI scaling factor for the specified window handle.
    /// </summary>
    /// <remarks>This method queries the device context associated with the specified window to determine its
    /// horizontal DPI. The returned scaling factor can be used to adjust rendering or layout for high-DPI
    /// displays.</remarks>
    /// <param name="hwnd">The handle to the window for which to retrieve the DPI scaling factor.</param>
    /// <returns>The scaling factor as a double, where 1.0 represents 96 DPI (100% scaling). Values greater than 1.0 indicate
    /// higher DPI settings.</returns>
    public static double GetScale(HWND hwnd)
    {
        if (hwnd != HWND.NULL)
        {
            var windowDpi = TerraFX.Interop.Windows.Windows.GetDpiForWindow(hwnd);
            if (windowDpi > 0)
                return windowDpi / 96.0;
        }

        var hdc = TerraFX.Interop.Windows.Windows.GetDC(hwnd);
        if (hdc == HDC.NULL)
            return 1.0;

        try
        {
            var dpiX = TerraFX.Interop.Windows.Windows.GetDeviceCaps(hdc, 88); // LOGPIXELSX
            return dpiX > 0 ? dpiX / 96.0 : 1.0;
        }
        finally
        {
            _ = TerraFX.Interop.Windows.Windows.ReleaseDC(hwnd, hdc);
        }
    }
}