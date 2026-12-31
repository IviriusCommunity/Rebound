// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Rebound.Core;
using Rebound.Core.UI;
using Rebound.Forge;
using Rebound.Hub.Cards;

using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;

using Windows.System;
using Windows.UI;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Hub.Views;

internal sealed partial class HomePage : Page
{
    private ObservableCollection<LinkCard> LinkCards { get; } =
    [
        new LinkCard
        {
            Title = "Ivirius Text Editor",
            Description = LocalizedResource.GetLocalizedString("HomeTextEditorDesc"),
            IconPath = "/Assets/AppIcons/IviriusTextEditor.png",
            Link = "https://ivirius.com/ivirius-text-editor/"
        },
        new LinkCard
        {
            Title = "Ivirius Text Editor Plus",
            Description = LocalizedResource.GetLocalizedString("HomeTextEditorPlusDesc"),
            IconPath = "/Assets/AppIcons/IviriusTextEditorPlus.png",
            Link = "https://ivirius.com/ivirius-text-editor-plus/"
        },
        new LinkCard
        {
            Title = "Rebound",
            Description = LocalizedResource.GetLocalizedString("HomeReboundDesc"),
            IconPath = "/Assets/AppIcons/Rebound.ico",
            Link = "https://ivirius.com/rebound/"
        },
        new LinkCard
        {
            Title = LocalizedResource.GetLocalizedString("HomeDocsTitle"),
            Description = LocalizedResource.GetLocalizedString("HomeDocsDesc"),
            IconPath = "/Assets/Glyphs/Docs.png",
            Link = "https://ivirius.com/docs/"
        },
        new LinkCard
        {
            Title = LocalizedResource.GetLocalizedString("HomeDiscordTitle"),
            Description = LocalizedResource.GetLocalizedString("HomeDiscordDesc"),
            IconPath = "/Assets/Glyphs/DiscordLogo.png",
            Link = "https://ivirius.com/discord/"
        }
    ];

    private ObservableCollection<AppCard> AppCards { get; } =
    [
        new AppCard
        {
            Title = "Ambie",
            Description = LocalizedResource.GetLocalizedString("HomeAppAmbieDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Ambie.png",
            PicturePath = "/Assets/AppBanners/Ambie.png",
            Link = "https://ambieapp.com/",
            Publisher = "Jenius Apps",
            AccentColor = Color.FromArgb(255, 254, 206, 94),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "Character Map UWP",
            Description = LocalizedResource.GetLocalizedString("HomeAppCharacterMapDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Character Map UWP.png",
            PicturePath = "/Assets/AppBanners/Character Map UWP.png",
            Link = "ms-windows-store://pdp/?ProductId=9wzdncrdxf41",
            Publisher = "Edi Wang",
            AccentColor = Color.FromArgb(255, 53, 193, 241),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "Fairmark",
            Description = LocalizedResource.GetLocalizedString("HomeAppFairmarkDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Fairmark.png",
            PicturePath = "/Assets/AppBanners/Fairmark.png",
            Link = "ms-windows-store://pdp/?ProductId=9pdm2qk92715",
            Publisher = "shefer's labs",
            AccentColor = Color.FromArgb(255, 142, 90, 220),
            AccentTextColor = Color.FromArgb(255, 255, 255, 255)
        },
        new AppCard
        {
            Title = "Files",
            Description = LocalizedResource.GetLocalizedString("HomeAppFilesDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Files.png",
            PicturePath = "/Assets/AppBanners/Files.png",
            Link = "https://files.community/",
            Publisher = "Yair A",
            AccentColor = Color.FromArgb(255, 179, 67, 12),
            AccentTextColor = Color.FromArgb(255, 255, 255, 255)
        },
        new AppCard
        {
            Title = "Fluent Store",
            Description = LocalizedResource.GetLocalizedString("HomeAppFluentStoreDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Fluent Store.png",
            PicturePath = "/Assets/AppBanners/Fluent Store.png",
            Link = "https://josh.askharoun.com/fluentstore",
            Publisher = "yoshiask",
            AccentColor = Color.FromArgb(255, 57, 255, 192),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "FluentHub",
            Description = LocalizedResource.GetLocalizedString("HomeAppFluentHubDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/FluentHub.png",
            PicturePath = "/Assets/AppBanners/FluentHub.png",
            Link = "ms-windows-store://pdp/?ProductId=9nkb9hx8rjz3",
            Publisher = "0x5BFA",
            AccentColor = Color.FromArgb(255, 224, 60, 191),
            AccentTextColor = Color.FromArgb(255, 255, 255, 255)
        },
        new AppCard
        {
            Title = "Fluetro PDF",
            Description = LocalizedResource.GetLocalizedString("HomeAppFluetroDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Fluetro.png",
            PicturePath = "/Assets/AppBanners/Fluetro.png",
            Link = "ms-windows-store://pdp/?ProductId=9nsr7b2lt6ln",
            Publisher = "FireCubeStudios",
            AccentColor = Color.FromArgb(255, 209, 0, 0),
            AccentTextColor = Color.FromArgb(255, 255, 255, 255)
        },
        new AppCard
        {
            Title = "PowerToys",
            Description = LocalizedResource.GetLocalizedString("HomeAppPowerToysDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/PowerToys.png",
            PicturePath = "/Assets/AppBanners/PowerToys.png",
            Link = "https://learn.microsoft.com/en-us/windows/powertoys/",
            Publisher = "Microsoft Corporation",
            AccentColor = Color.FromArgb(255, 255, 228, 161),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "Scanner",
            Description = LocalizedResource.GetLocalizedString("HomeAppScannerDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Scanner.png",
            PicturePath = "/Assets/AppBanners/Scanner.png",
            Link = "https://simon-knuth.github.io/scanner/",
            Publisher = "Simon Knuth",
            AccentColor = Color.FromArgb(255, 255, 143, 107),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "Screenbox",
            Description = LocalizedResource.GetLocalizedString("HomeAppScreenboxDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Screenbox.png",
            PicturePath = "/Assets/AppBanners/Screenbox.png",
            Link = "ms-windows-store://pdp/?ProductId=9ntsnmsvcb5l",
            Publisher = "Tung H.",
            AccentColor = Color.FromArgb(255, 53, 193, 241),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "SecureFolderFS",
            Description = LocalizedResource.GetLocalizedString("HomeAppSecureFolderFSDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/SecureFolderFS.png",
            PicturePath = "/Assets/AppBanners/SecureFolderFS.png",
            Link = "ms-windows-store://pdp/?ProductId=9NZ7CZRN7GG8",
            Publisher = "d2dyno",
            AccentColor = Color.FromArgb(255, 53, 193, 241),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "WindowSill",
            Description = LocalizedResource.GetLocalizedString("HomeAppWindowSillDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/WindowSill.png",
            PicturePath = "/Assets/AppBanners/WindowSill.png",
            Link = "https://getwindowsill.app/",
            Publisher = "etiennebaudoux",
            AccentColor = Color.FromArgb(255, 255, 159, 164),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "Wino Mail",
            Description = LocalizedResource.GetLocalizedString("HomeAppWinoMailDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/WinoMail.png",
            PicturePath = "/Assets/AppBanners/Wino Mail.png",
            Link = "ms-windows-store://pdp/?ProductId=9ncrcvjc50wl",
            Publisher = "Burak Kaan Köse",
            AccentColor = Color.FromArgb(255, 53, 193, 241),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "Wintoys",
            Description = LocalizedResource.GetLocalizedString("HomeAppWintoysDesc"),
            IconPath = "/Assets/AppIcons/PartnerApps/Wintoys.png",
            PicturePath = "/Assets/AppBanners/Wintoys.png",
            Link = "ms-windows-store://pdp/?ProductId=9p8ltpgcbzxd",
            Publisher = "Bogdan Pătrăucean",
            AccentColor = Color.FromArgb(255, 200, 200, 200),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
    ];

    private static bool _legacyCheckCompleted;

    public HomePage() => InitializeComponent();

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await App.ReboundService.EnsureInitializedAsync().ConfigureAwait(true);

            if (_legacyCheckCompleted)
                return;

            _legacyCheckCompleted = true;

            if (LegacyReboundRemover.OldReboundExists())
            {
                await App.ReboundService.DialogLock.WaitAsync().ConfigureAwait(true);
                try
                {
                    var xamlRoot = XamlRoot ?? App.MainWindow?.Content?.XamlRoot;
                    if (xamlRoot is null)
                        return;

                    var dialog = new ContentDialog
                    {
                        Title = LocalizedResource.GetLocalizedString("OldReboundDialogTitle"),
                        Content = LocalizedResource.GetLocalizedString("OldReboundDialogContent"),
                        PrimaryButtonText = LocalizedResource.GetLocalizedString("OldReboundDialogPrimary"),
                        CloseButtonText = LocalizedResource.GetLocalizedString("CommonCancel"),
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = xamlRoot
                    };
                    var result = await dialog.ShowAsync();
                    switch (result)
                    {
                        case ContentDialogResult.Primary:
                            LegacyReboundRemover.DeleteOldRebound();
                            break;
                        case ContentDialogResult.None:
                            Application.Current.Exit();
                            break;
                    }
                }
                finally
                {
                    App.ReboundService.DialogLock.Release();
                }
            }
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "HomePage",
                "Failed during HomePage initialization.",
                LogMessageSeverity.Error,
                ex);
        }
    }

    [RelayCommand]
    public static async Task LaunchAsync(string uri)
    {
        try
        {
            await Launcher.LaunchUriAsync(new(uri));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "HomePage",
                $"Failed to launch URI '{uri}'.",
                LogMessageSeverity.Error,
                ex);
        }
    }
}