// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
#if !STORE_DISTRIBUTION
using CommunityToolkit.WinUI.Helpers;
#endif

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

using Rebound.Core;
using Rebound.Core.UI;
using Rebound.Forge;
using Rebound.Forge.Mods;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
#if !STORE_DISTRIBUTION
using System.Net.Http;
#endif
using System.Threading.Tasks;

using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Markup;

using NavigationViewItem = Microsoft.UI.Xaml.Controls.NavigationViewItem;

#pragma warning disable CA2007 // Consider calling ConfigureAwait on the awaited task
#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Hub.Views;

internal partial class SearchResult : ObservableObject
{
    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial Type? PageType { get; set; }
    [ObservableProperty] public partial object? Parameter { get; set; }

    public override string ToString() => Title;
}

internal sealed partial class ShellPage : Page
{
    private readonly List<SearchResult> SearchResults = new();
    private readonly ObservableCollection<SearchResult> Suggestions = new();

    // Store all catalog mod related nav items and search results separately for toggling
    private readonly List<SearchResult> _catalogSearchResults = new();
    private readonly List<NavigationViewItem> _catalogNavItems = new();
    private readonly List<NavigationViewItem> _categoryItems = new();
    private object? _currentNavigationParameter;
    private string _lastUserQuery = string.Empty;

    public ShellPage()
    {
        InitializeComponent();
        NavigationViewControl.SelectedItem = HomeItem;
        NavigateTo(typeof(HomePage));

        // Group mods by category
        var categoryGroups = Catalog.Mods
            .GroupBy(m => m.Category)
            .OrderBy(g => g.Key);

        foreach (var categoryGroup in categoryGroups)
        {
            var categoryItem = new NavigationViewItem
            {
                Content = categoryGroup.Key switch
                {
                    ModCategory.General => LocalizedResource.GetLocalizedString("CategoryGeneral"),
                    ModCategory.Productivity => LocalizedResource.GetLocalizedString("CategoryProductivity"),
                    ModCategory.SystemAdministration => LocalizedResource.GetLocalizedString("CategorySystemAdministration"),
                    ModCategory.Customization => LocalizedResource.GetLocalizedString("CategoryCustomization"),
                    ModCategory.Extras => LocalizedResource.GetLocalizedString("CategoryExtras"),
                    ModCategory.Sideloaded => LocalizedResource.GetLocalizedString("CategorySideloaded"),
                    _ => "\uE897"
                },
                Tag = categoryGroup.Key.ToString(),
                SelectsOnInvoked = false,
                Icon = new FontIcon
                {
                    Glyph = categoryGroup.Key switch
                    {
                        ModCategory.General => "\uE8B0",
                        ModCategory.Productivity => "\uE762",
                        ModCategory.SystemAdministration => "\uEA18",
                        ModCategory.Customization => "\uE771",
                        ModCategory.Extras => "\uE794",
                        ModCategory.Sideloaded => "\uE74C",
                        _ => "\uE897"
                    }
                }
            };

            var modNavItems = new List<NavigationViewItem>();
            var modSearchResults = new List<SearchResult>();

            foreach (var mod in categoryGroup)
            {
                var modItem = new NavigationViewItem
                {
                    Content = new TextBlock { Text = mod.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                    Tag = mod.Name,
                    Icon = new ImageIcon { Source = new BitmapImage(new Uri(mod.Icon!)) }
                };

                var searchResult = new SearchResult
                {
                    Title = mod.Name!,
                    PageType = typeof(ModPage),
                    Parameter = mod
                };

                modNavItems.Add(modItem);
                modSearchResults.Add(searchResult);
            }

            // Add mod items as children of category item
            foreach (var modItem in modNavItems)
            {
                categoryItem.MenuItems.Add(modItem);
            }

            _catalogNavItems.AddRange(modNavItems);
            _catalogSearchResults.AddRange(modSearchResults);
            _categoryItems.Add(categoryItem);
        }

        // Add static items to SearchResults directly
        SearchResults.Add(new SearchResult { Title = LocalizedResource.GetLocalizedString("ShellHomeItem.Content"), PageType = typeof(HomePage) });
        SearchResults.Add(new SearchResult { Title = LocalizedResource.GetLocalizedString("ShellReboundItem.Content"), PageType = typeof(ReboundPage) });
        SearchResults.Add(new SearchResult { Title = LocalizedResource.GetLocalizedString("NavSettings"), PageType = typeof(SettingsPage) });

        Loaded += ShellPage_Loaded;

        App.ReboundService.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(App.ReboundService.IsReboundEnabled))
            {
                var enabled = App.ReboundService.IsReboundEnabled;
                if (DispatcherQueue.HasThreadAccess)
                    ToggleCatalogMods(enabled);
                else
                    DispatcherQueue.TryEnqueue(() => ToggleCatalogMods(enabled));
            }
        };

        // Initialize based on current state
        ToggleCatalogMods(App.ReboundService.IsReboundEnabled);
    }

    public void NavigateTo(Type pageType, object? parameter = null)
    {
        if (MainFrame.CurrentSourcePageType == pageType &&
            (pageType != typeof(ModPage) ||
             (MainFrame.Content is ModPage modPage
                 ? ReferenceEquals(modPage.Mod, parameter)
                 : ReferenceEquals(_currentNavigationParameter, parameter))))
        {
            return;
        }

        _currentNavigationParameter = parameter;
        MainFrame.Navigate(pageType, parameter);
    }

    private void SelectModNavItem(Mod mod)
    {
        var ancestors = new Stack<NavigationViewItem>();
        if (FindNavItemByContent(NavigationViewControl.MenuItems, mod.Name ?? string.Empty, out var navItem, ancestors) && navItem != null)
        {
            foreach (var ancestor in ancestors)
                ancestor.IsExpanded = true;

            NavigationViewControl.SelectedItem = navItem;
        }
    }

    internal void NavigateToMod(Mod mod)
    {
        SelectModNavItem(mod);
        NavigateTo(typeof(ModPage), mod);
    }

    internal void NavigateByRoute(string route)
    {
        var trimmed = route.Trim('/', '\\', ' ');
        if (string.IsNullOrEmpty(trimmed) || trimmed.Equals("home", StringComparison.OrdinalIgnoreCase))
        {
            NavigationViewControl.SelectedItem = HomeItem;
            NavigateTo(typeof(HomePage));
            return;
        }

        if (trimmed.Equals("rebound", StringComparison.OrdinalIgnoreCase))
        {
            NavigationViewControl.SelectedItem = ReboundItem;
            NavigateTo(typeof(ReboundPage));
            return;
        }

        if (trimmed.Equals("settings", StringComparison.OrdinalIgnoreCase))
        {
            NavigationViewControl.SelectedItem = NavigationViewControl.SettingsItem;
            NavigateTo(typeof(SettingsPage));
            return;
        }

        var modQuery = trimmed.StartsWith("mod/", StringComparison.OrdinalIgnoreCase)
            ? trimmed[4..]
            : trimmed;
        modQuery = Uri.UnescapeDataString(modQuery);

        var mod = Catalog.Mods.FirstOrDefault(m =>
            string.Equals(m.Name, modQuery, StringComparison.OrdinalIgnoreCase) ||
            (m.Id.HasValue && string.Equals(m.Id.Value.ToString(), modQuery, StringComparison.OrdinalIgnoreCase)));

        if (mod != null)
        {
            NavigateToMod(mod);
        }
    }

    private void ToggleCatalogMods(bool isEnabled)
    {
        if (isEnabled)
        {
            // Add categories with their children (mods)
            foreach (var categoryItem in _categoryItems)
            {
                if (!NavigationViewControl.MenuItems.Contains(categoryItem))
                {
                    NavigationViewControl.MenuItems.Add(categoryItem);
                }
            }

            // Add catalog search results
            foreach (var searchResult in _catalogSearchResults)
            {
                if (!SearchResults.Contains(searchResult))
                    SearchResults.Add(searchResult);
            }

            if (MainFrame.Content is ModPage { Mod: { } activeMod })
            {
                SelectModNavItem(activeMod);
            }
        }
        else
        {
            // Remove all category items (and thus mods)
            foreach (var categoryItem in _categoryItems)
            {
                NavigationViewControl.MenuItems.Remove(categoryItem);
            }

            // Remove catalog mod search results
            foreach (var searchResult in _catalogSearchResults)
            {
                SearchResults.Remove(searchResult);
            }

            if (MainFrame.CurrentSourcePageType == typeof(ModPage))
            {
                NavigationViewControl.SelectedItem = ReboundItem;
                NavigateTo(typeof(ReboundPage));
            }
        }

        Suggestions.Clear();
        foreach (var item in SearchResults)
            Suggestions.Add(item);
    }

#if STORE_DISTRIBUTION
    private void ShellPage_Loaded(object sender, RoutedEventArgs e)
    {
        _ = App.ReboundService.EnsureInitializedAsync();
    }
#else
    private async void ShellPage_Loaded(object sender, RoutedEventArgs e)
    {
        _ = App.ReboundService.EnsureInitializedAsync();
        await CheckForUpdates();
    }
#endif

#if !STORE_DISTRIBUTION
    public async Task CheckForUpdates()
    {
        try
        {
            if (NetworkHelper.Instance.ConnectionInformation.ConnectionType != ConnectionType.Unknown)
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var url = "https://ivirius.com/reboundhubversion.txt";
                var webContent = await client.GetStringAsync(new Uri(url));

                if (TryParseReboundVersion(webContent, out var remoteVersion) &&
                    TryParseReboundVersion(Variables.ReboundVersion, out var currentVersion) &&
                    remoteVersion! > currentVersion!)
                {
                    DispatcherQueue.TryEnqueue(() => UpdateItem.Visibility = Visibility.Visible);
                }
            }
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "ShellPage Check For Updates",
                "Failed to check for updates.",
                LogMessageSeverity.Error,
                ex);
        }
    }

    private static bool TryParseReboundVersion(string? raw, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Contains('\n', StringComparison.Ordinal) ||
            trimmed.Contains('\r', StringComparison.Ordinal) ||
            trimmed.Contains('<', StringComparison.Ordinal) ||
            trimmed.Length > 128)
        {
            return false;
        }

        var spaceIndex = trimmed.IndexOf(' ', StringComparison.Ordinal);
        var token = spaceIndex >= 0 ? trimmed[..spaceIndex] : trimmed;

        if (token.StartsWith('v') || token.StartsWith('V'))
            token = token[1..];

        if (!Version.TryParse(token, out var parsed))
            return false;

        version = new Version(
            parsed.Major,
            parsed.Minor,
            parsed.Build < 0 ? 0 : parsed.Build,
            parsed.Revision < 0 ? 0 : parsed.Revision);
        return true;
    }
#endif

    private static async Task LaunchExternalUriAsync(string uri)
    {
        try
        {
            await Launcher.LaunchUriAsync(new Uri(uri));
        }
        catch (Exception ex)
        {
            ReboundLogger.WriteToLog(
                "ShellPage",
                $"Failed to launch URI '{uri}'.",
                LogMessageSeverity.Error,
                ex);
        }
    }

    private void NavigationViewControl_ItemInvoked(Microsoft.UI.Xaml.Controls.NavigationView sender, Microsoft.UI.Xaml.Controls.NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked)
        {
            NavigateTo(typeof(SettingsPage));
            return;
        }

        if (args.InvokedItemContainer is NavigationViewItem item && item.Tag is string tag)
        {
            switch (tag)
            {
                case "Home":
                    NavigateTo(typeof(HomePage));
                    break;
                case "Rebound":
                    NavigateTo(typeof(ReboundPage));
                    break;
#if !STORE_DISTRIBUTION
                case "Update":
                    _ = LaunchExternalUriAsync("https://ivirius.com/download/rebound/");
                    break;
#endif
                case "Feedback":
                    _ = LaunchExternalUriAsync("https://ivirius.com/contact/");
                    break;
                default:
                    var mod = Catalog.Mods.FirstOrDefault(m => m.Name == tag);
                    if (mod != null)
                    {
                        NavigateTo(typeof(ModPage), mod);
                    }
                    break;
            }
        }
    }

    private void NavigateToSearchResult(SearchResult result)
    {
        if (result.PageType == null)
            return;

        if (result.Parameter is Mod mod)
        {
            NavigateToMod(mod);
            return;
        }

        NavigateTo(result.PageType, result.Parameter);

        if (result.PageType == typeof(SettingsPage))
        {
            NavigationViewControl.SelectedItem = NavigationViewControl.SettingsItem;
            return;
        }

        var ancestors = new Stack<NavigationViewItem>();
        if (FindNavItemByContent(NavigationViewControl.MenuItems, result.Title, out var navItem, ancestors) && navItem != null)
        {
            foreach (var ancestor in ancestors)
                ancestor.IsExpanded = true;

            NavigationViewControl.SelectedItem = navItem;
        }
    }

    private void AutoSuggestBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is not SearchResult result)
        {
            sender.Text = _lastUserQuery;
            return;
        }

        sender.Text = result.PageType == null ? _lastUserQuery : result.Title;
    }

    private void AutoSuggestBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is SearchResult chosen)
        {
            if (chosen.PageType == null)
            {
                sender.Text = _lastUserQuery;
                return;
            }

            NavigateToSearchResult(chosen);
            return;
        }

        var query = args.QueryText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(query))
            return;

        var exactMatch = SearchResults.FirstOrDefault(r =>
            r.PageType != null && string.Equals(r.Title, query, StringComparison.OrdinalIgnoreCase));

        if (exactMatch != null)
        {
            NavigateToSearchResult(exactMatch);
            return;
        }

        string[] tokens = query.ToUpperInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var match = SearchResults.FirstOrDefault(r =>
            r.PageType != null &&
            !string.IsNullOrEmpty(r.Title) &&
            tokens.All(t => r.Title.Contains(t, StringComparison.InvariantCultureIgnoreCase)));

        if (match != null)
        {
            NavigateToSearchResult(match);
        }
    }

    private bool FindNavItemByContent(IEnumerable<object> items, string content, out NavigationViewItem? foundItem, Stack<NavigationViewItem> ancestors)
    {
        foreach (var item in items)
        {
            if (item is NavigationViewItem navItem)
            {
                var text = navItem.Content is TextBlock textBlock ? textBlock.Text : navItem.Content?.ToString();
                if (text == content)
                {
                    foundItem = navItem;
                    return true;
                }

                if (navItem.MenuItems?.Count > 0)
                {
                    ancestors.Push(navItem);
                    if (FindNavItemByContent(navItem.MenuItems, content, out foundItem, ancestors))
                        return true;
                    ancestors.Pop();
                }
            }
        }

        foundItem = null;
        return false;
    }

    // Overload for FindNavItemByContent without ancestors stack (returns the found item)
    private bool FindNavItemByContent(IEnumerable<object> items, string content, out NavigationViewItem? foundItem)
    {
        var ancestors = new Stack<NavigationViewItem>();
        return FindNavItemByContent(items, content, out foundItem, ancestors);
    }

    private void AutoSuggestBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
            return;

        _lastUserQuery = sender.Text ?? string.Empty;
        string query = _lastUserQuery.Trim();

        List<SearchResult> suitableItems;

        if (string.IsNullOrEmpty(query))
        {
            suitableItems = SearchResults.ToList();
        }
        else
        {
            string[] tokens = query.ToUpperInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            suitableItems = SearchResults
                .Where(r => !string.IsNullOrEmpty(r.Title) &&
                            tokens.All(t => r.Title.Contains(t, StringComparison.InvariantCultureIgnoreCase)))
                .ToList();
        }

        if (suitableItems.Count == 0)
        {
            suitableItems.Add(new SearchResult
            {
                Title = LocalizedResource.GetLocalizedString("SearchNoResults"),
                PageType = null,
                Parameter = null
            });
        }

        Suggestions.Clear();
        foreach (var item in suitableItems)
            Suggestions.Add(item);
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args)
    {
        NavigationViewControl.IsPaneOpen = !NavigationViewControl.IsPaneOpen;
    }
}
