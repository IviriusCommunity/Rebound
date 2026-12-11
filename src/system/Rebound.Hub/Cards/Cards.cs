// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;

using System;
using System.Threading.Tasks;

using Windows.System;
using Windows.UI;

namespace Rebound.Hub.Cards;

public partial class LinkCard
{

    [RelayCommand]
    public static async Task LaunchAsync(string uri)
        => await Launcher.LaunchUriAsync(new(uri));

    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? IconPath { get; set; }
    public string? Link { get; set; }
}

internal partial class AppCard
{

    [RelayCommand]
    public static async Task LaunchAsync(string uri)
        => await Launcher.LaunchUriAsync(new(uri));

    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? IconPath { get; set; }
    public string? PicturePath { get; set; }
    public string? Link { get; set; }
    public string? Publisher { get; set; }
    public Color AccentColor { get; set; }
    public Color AccentTextColor { get; set; }
}
