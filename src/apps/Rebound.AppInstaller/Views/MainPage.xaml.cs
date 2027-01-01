// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using System.Threading.Tasks;

namespace Rebound.AppInstaller.Views;

internal sealed partial class MainPage : Page
{
    public MainPage()
    {
        InitializeComponent();
    }

    [RelayCommand]
    private static async Task InstallAsync()
    {
        
    }
}