// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Rebound.Core;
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
            Description = "Fluent WordPad app for Windows 10 and 11.",
            IconPath = "/Assets/AppIcons/IviriusTextEditor.png",
            Link = "https://ivirius.com/ivirius-text-editor/"
        },
        new LinkCard
        {
            Title = "Ivirius Text Editor Plus",
            Description = "Fluent WordPad app with advanced features and beautiful UI.",
            IconPath = "/Assets/AppIcons/IviriusTextEditorPlus.png",
            Link = "https://ivirius.com/ivirius-text-editor-plus/"
        },
        new LinkCard
        {
            Title = "Rebound",
            Description = "The first WinUI Windows mod that aims to bring consistency to the OS.",
            IconPath = "/Assets/AppIcons/Rebound.ico",
            Link = "https://ivirius.com/rebound/"
        },
        new LinkCard
        {
            Title = "Docs",
            Description = "Learn more about how to use Ivirius apps and contribute to projects.",
            IconPath = "/Assets/Glyphs/Docs.png",
            Link = "https://ivirius.com/docs/"
        },
        new LinkCard
        {
            Title = "Discord Server",
            Description = "Talk with the developers, give feedback, and have a good time in our Discord server!",
            IconPath = "/Assets/Glyphs/DiscordLogo.png",
            Link = "https://ivirius.com/discord/"
        }
    ];

    private ObservableCollection<AppCard> AppCards { get; } =
    [
        new AppCard
        {
            Title = "Ambie",
            Description = "Focus, study, or relax. Sounds for every mood.",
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
            Description = "A modern, native UWP replacement for the Win32 Character Map.",
            IconPath = "/Assets/AppIcons/PartnerApps/Character Map UWP.png",
            PicturePath = "/Assets/AppBanners/Character Map UWP.png",
            Link = "https://apps.microsoft.com/detail/9wzdncrdxf41",
            Publisher = "Edi Wang",
            AccentColor = Color.FromArgb(255, 53, 193, 241),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "Fairmark",
            Description = "Privacy-focused, local-first note-taking app built for control and simplicity.",
            IconPath = "/Assets/AppIcons/PartnerApps/Fairmark.png",
            PicturePath = "/Assets/AppBanners/Fairmark.png",
            Link = "https://apps.microsoft.com/detail/9pdm2qk92715",
            Publisher = "shefer's labs",
            AccentColor = Color.FromArgb(255, 142, 90, 220),
            AccentTextColor = Color.FromArgb(255, 255, 255, 255)
        },
        new AppCard
        {
            Title = "Files",
            Description = "Fluent file explorer app for Windows 10 and 11.",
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
            Description = "A unifying frontend for Windows app stores and package managers.",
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
            Description = "Stylish yet powerful GitHub client for Windows.",
            IconPath = "/Assets/AppIcons/PartnerApps/FluentHub.png",
            PicturePath = "/Assets/AppBanners/FluentHub.png",
            Link = "https://apps.microsoft.com/detail/9nkb9hx8rjz3",
            Publisher = "0x5BFA",
            AccentColor = Color.FromArgb(255, 224, 60, 191),
            AccentTextColor = Color.FromArgb(255, 255, 255, 255)
        },
        new AppCard
        {
            Title = "Fluetro PDF",
            Description = "Modern pdf viewer designed for Windows 11.",
            IconPath = "/Assets/AppIcons/PartnerApps/Fluetro.png",
            PicturePath = "/Assets/AppBanners/Fluetro.png",
            Link = "https://apps.microsoft.com/detail/9nsr7b2lt6ln",
            Publisher = "FireCubeStudios",
            AccentColor = Color.FromArgb(255, 209, 0, 0),
            AccentTextColor = Color.FromArgb(255, 255, 255, 255)
        },
        new AppCard
        {
            Title = "PowerToys",
            Description = "A set of utilities for power users to tune their Windows experience.",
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
            Description = "An all-in-one scanner app built for the Universal Windows Platform.",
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
            Description = "Modern media player for all your devices.",
            IconPath = "/Assets/AppIcons/PartnerApps/Screenbox.png",
            PicturePath = "/Assets/AppBanners/Screenbox.png",
            Link = "https://apps.microsoft.com/detail/9ntsnmsvcb5l",
            Publisher = "Tung H.",
            AccentColor = Color.FromArgb(255, 53, 193, 241),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "SecureFolderFS",
            Description = "SecureFolderFS lets you securely access your files.",
            IconPath = "/Assets/AppIcons/PartnerApps/SecureFolderFS.png",
            PicturePath = "/Assets/AppBanners/SecureFolderFS.png",
            Link = "https://www.microsoft.com/store/apps/9NZ7CZRN7GG8",
            Publisher = "d2dyno",
            AccentColor = Color.FromArgb(255, 53, 193, 241),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "WindowSill",
            Description = "Customizable command bar for power users.",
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
            Description = "Native mail client for Windows device families.",
            IconPath = "/Assets/AppIcons/PartnerApps/WinoMail.png",
            PicturePath = "/Assets/AppBanners/Wino Mail.png",
            Link = "https://apps.microsoft.com/detail/9ncrcvjc50wl",
            Publisher = "Burak Kaan Köse",
            AccentColor = Color.FromArgb(255, 53, 193, 241),
            AccentTextColor = Color.FromArgb(255, 0, 0, 0)
        },
        new AppCard
        {
            Title = "Wintoys",
            Description = "Unlock the full potential of the operating system.",
            IconPath = "/Assets/AppIcons/PartnerApps/Wintoys.png",
            PicturePath = "/Assets/AppBanners/Wintoys.png",
            Link = "https://apps.microsoft.com/detail/9p8ltpgcbzxd",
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
                        Title = "Old Rebound Installation Detected",
                        Content = "An old installation of Rebound was detected on your system. In order to proceed, please remove the old installation.",
                        PrimaryButtonText = "Remove Old Rebound",
                        CloseButtonText = "Cancel",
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