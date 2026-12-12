// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI.Xaml;
using System;
using WinUIEx;

namespace Rebound.Hub;

internal sealed partial class MainWindow : WindowEx
{
    public MainWindow()
        => InitializeComponent();

    private void RootFrame_Loaded(object sender, RoutedEventArgs e)
    {
        if (RootFrame.Content is null)
            RootFrame.Navigate(typeof(Views.ShellPage));

        if (!string.IsNullOrEmpty(App.PendingProtocolRoute) && RootFrame.Content is Views.ShellPage shellPage)
        {
            var route = App.PendingProtocolRoute;
            App.PendingProtocolRoute = null;
            shellPage.NavigateByRoute(route);
        }
    }
}