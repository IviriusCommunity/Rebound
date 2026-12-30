// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Rebound.AppInstaller.Views;
using WinUIEx;

namespace Rebound.AppInstaller;

internal sealed partial class MainWindow : WindowEx
{
    public MainWindow()
    {
        InitializeComponent();
        MainFrame.Navigate(typeof(MainPage));
    }
}