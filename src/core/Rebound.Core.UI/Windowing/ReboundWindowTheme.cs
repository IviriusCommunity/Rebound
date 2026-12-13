// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.WinUI.Helpers;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using WinUIEx;

namespace Rebound.Core.UI.Windowing;

public static unsafe class ReboundWindowTheme
{
    public static void Register(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        ApplyTheme(window, Microsoft.UI.Xaml.Application.Current.RequestedTheme);

        var listener = new ThemeListener();

        void OnThemeChanged(ThemeListener t)
        {
            ApplyTheme(window, t.CurrentTheme);
        }

        void OnClosed(object sender, WindowEventArgs args)
        {
            window.Closed -= OnClosed;
            listener.ThemeChanged -= OnThemeChanged;
            listener.Dispose();
        }

        listener.ThemeChanged += OnThemeChanged;
        window.Closed += OnClosed;
    }

    private static void ApplyTheme(Window window, ApplicationTheme theme)
    {
        var darkMode = (TerraFX.Interop.Windows.BOOL)(theme == ApplicationTheme.Dark);
        var hwnd = window.GetWindowHandle();
        if (hwnd != 0)
        {
            TerraFX.Interop.Windows.Windows.DwmSetWindowAttribute(
                new((void*)hwnd),
                (uint)TerraFX.Interop.Windows.DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE,
                &darkMode,
                (uint)sizeof(TerraFX.Interop.Windows.BOOL));
        }

        if (window.AppWindow is not null)
        {
            window.AppWindow.TitleBar.ButtonForegroundColor = darkMode ? Colors.White : Colors.Black;
        }
    }
}
