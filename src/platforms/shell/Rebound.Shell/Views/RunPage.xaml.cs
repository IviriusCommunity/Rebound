// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using CommunityToolkit.Mvvm.Input;

using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;

using Rebound.Core;
using Rebound.Core.Native.Wrappers;

using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

using Windows.System;
using Windows.UI.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

using WinUIEx;

#pragma warning disable CA1031 // Do not catch general exception types

namespace Rebound.Shell.Run;

internal sealed partial class RunWindow : Page
{
    private static readonly object _historyLock = new();

    public RunViewModel ViewModel { get; } = new();

    public RunWindow()
    {
        InitializeComponent();
        Loaded += (s, e) =>
        {
            ViewModel.RunHistory.Clear();
            var history = GetRunHistory();
            foreach (var item in history)
            {
                if (!string.IsNullOrWhiteSpace(item) && !ViewModel.RunHistory.Contains(item))
                    ViewModel.RunHistory.Add(item);
            }

            // Load last history entry into Path (if any)
            if (ViewModel.RunHistory.Count > 0)
                ViewModel.Path = ViewModel.RunHistory[^1];
            ViewModel.RunAsAdmin = false;
            InputBox.IsSuggestionListOpen = false;

            ViewModel._listener.SettingChanged += (s, e) => DispatcherQueue.TryEnqueue(ViewModel.UpdateSettings);
            ViewModel.UpdateSettings();
        };
    }

    public void PrepareForDisplay()
    {
        ViewModel.RunAsAdmin = false;
        InputBox.IsSuggestionListOpen = false;
    }

    public bool FocusInputBox()
        => InputBox.Focus(FocusState.Keyboard);

    protected override async void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is bool isFlyout && isFlyout)
        {
            BackdropElem.Visibility = Visibility.Collapsed;
            HeaderRow.Height = new(16);
            TitleBarElem.Visibility = Visibility.Collapsed;
        }
    }

    [RelayCommand]
    public static void Cancel()
        => App.CloseRunWindow();

    [RelayCommand]
    public async Task BrowseAsync()
    {
        if (XamlRoot?.ContentIslandEnvironment == null)
            return;

        var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            CommitButtonText = "Select",
            SuggestedStartLocation = PickerLocationId.ComputerFolder,
            ViewMode = PickerViewMode.List
        };

        picker.FileTypeFilter.Add(".exe");
        picker.FileTypeFilter.Add(".bat");
        picker.FileTypeFilter.Add(".cmd");
        picker.FileTypeFilter.Add(".com");
        picker.FileTypeFilter.Add(".msc");
        picker.FileTypeFilter.Add("*");

        var file = await picker.PickSingleFileAsync();
        if (file != null)
            ViewModel.Path = $"\"{file.Path}\""; // Wrap in quotes in case path has spaces
    }

    [GeneratedRegex("^\"([^\"]+)\"(.*)")]
    private static partial Regex QuotedPathRegex();


    [RelayCommand]
    public async Task RunAsync()
    {
        var down = CoreVirtualKeyStates.Down;
        var shiftPressed = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & down) == down;
        var ctrlPressed = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & down) == down;

        RunButton.Focus(FocusState.Programmatic);

        string input = ViewModel.Path.Trim();

        var result = RunCommandResolver.Execute(
            input,
            ViewModel.RunAsAdmin || (shiftPressed && ctrlPressed));

        if (!result.Success)
        {
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                await ShowErrorAsync(
                    result.Error,
                    string.IsNullOrWhiteSpace(input) ? "Run" : input).ConfigureAwait(true);
            }
            return;
        }

        ViewModel.RunHistory.Remove(input);
        ViewModel.RunHistory.Add(input);
        ViewModel.RunAsAdmin = false;

        var historySnapshot = new Collection<string>(ViewModel.RunHistory.ToList());
        Cancel();
        _ = Task.Run(() => SetRunHistory(historySnapshot));
    }

    private async Task ShowErrorAsync(string message, string title)
    {
        try
        {
            if (App.RunWindow != null)
            {
                await App.RunWindow.ShowMessageDialogAsync(message, title).ConfigureAwait(true);
                return;
            }

            var dialog = new Windows.UI.Popups.MessageDialog(message, title);
            if (XamlRoot?.ContentIslandEnvironment != null)
            {
                var hwnd = Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
                if (hwnd != 0)
                {
                    WinRT.Interop.InitializeWithWindow.Initialize(dialog, hwnd);
                }
            }
            await dialog.ShowAsync();
        }
        catch
        {
            if (XamlRoot != null)
            {
                try
                {
                    var cd = new ContentDialog
                    {
                        Title = title,
                        Content = message,
                        CloseButtonText = "OK",
                        XamlRoot = XamlRoot
                    };
                    await cd.ShowAsync();
                }
                catch
                {
                }
            }
        }
    }


    [RelayCommand]
    public void DeleteHistory()
    {
        ViewModel.RunHistory.Clear();
        SetRunHistory(ViewModel.RunHistory);
    }

    [LibraryImport("shell32.dll", EntryPoint = "#61")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial void RunFileDlg(
        void* hwnd,
        void* hIcon,
        char* lpstrDirectory,
        char* lpstrTitle,
        char* lpstrDescription,
        uint uFlags);

    [RelayCommand]
    public static void LaunchLegacy()
    {
        double scale =
            App.RunWindow?.Content?.XamlRoot?.RasterizationScale
            ?? App.RunFlyout?.RunPage?.XamlRoot?.RasterizationScale
            ?? 1.0;

        int iconSize = Math.Max(16, (int)(32 * scale));

        // Close Rebound Run before launching modal RunFileDlg on a dedicated STA thread so the UI thread never blocks
        App.CloseRunWindow();

        var thread = new Thread(() =>
        {
            unsafe
            {
                using StringPtr title = "Legacy Run";
                using StringPtr iconPath = Path.Combine(
                    AppContext.BaseDirectory,
                    "Assets",
                    "ReboundShell.ico");

                HANDLE icon = PInvoke.LoadImage(
                    HINSTANCE.Null,
                    iconPath.GetChars(),
                    GDI_IMAGE_TYPE.IMAGE_ICON,
                    iconSize,
                    iconSize,
                    IMAGE_FLAGS.LR_LOADFROMFILE);

                try
                {
                    RunFileDlg(
                        null,
                        icon.Value,
                        null,
                        title.GetChars(),
                        null,
                        0);
                }
                catch
                {
                }
                finally
                {
                    if (icon.Value != null)
                    {
                        PInvoke.DestroyIcon((HICON)icon.Value);
                    }
                }
            }
        })
        {
            Name = "Legacy Run Dialog Thread",
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void InputBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            var query = sender.Text.Trim();

            sender.ItemsSource = string.IsNullOrEmpty(query)
                ? ViewModel.RunHistory
                : ViewModel.RunHistory
                    .Where(item => item.Contains(
                        query,
                        StringComparison.CurrentCultureIgnoreCase))
                    .ToList();
        }
    }

    private static void InputBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string item)
            sender.Text = item;
    }

    private async void InputBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        try
        {
            await RunAsync().ConfigureAwait(true);
        }
        catch
        {
        }
    }

    private async void InputBox_SuggestionChosen(object sender, AutoSuggestBoxSuggestionChosenEventArgs e)
    {
        if (!InputBox.IsSuggestionListOpen)
        {
            try
            {
                await RunAsync().ConfigureAwait(true);
            }
            catch
            {
            }
        }
    }

    public static Collection<string> GetRunHistory(Collection<string>? defaultValue = null)
    {
        lock (_historyLock)
        {
            try
            {
                var filePath = Path.Combine(Variables.ReboundDataFolder, "RunHistory", $"history.xml");

                if (!Directory.Exists(Variables.ReboundDataFolder))
                    Directory.CreateDirectory(Variables.ReboundDataFolder);

                if (!Directory.Exists(Path.Combine(Variables.ReboundDataFolder, "RunHistory")))
                    Directory.CreateDirectory(Path.Combine(Variables.ReboundDataFolder, "RunHistory"));

                if (!File.Exists(filePath))
                    return defaultValue ?? [];

                var doc = new XmlDocument();
                doc.Load(filePath);

                // Example XPath: //Settings/MyHistoryKey/Entry
                var nodes = doc.SelectNodes($"//Settings/RunHistory/Entry");
                if (nodes == null || nodes.Count == 0)
                    return defaultValue ?? [];

                var list = new Collection<string>();
                foreach (XmlNode node in nodes)
                {
                    if (!string.IsNullOrWhiteSpace(node.InnerText))
                        list.Add(node.InnerText);
                }

                return list;
            }
            catch
            {
                return defaultValue ?? [];
            }
        }
    }

    public static void SetRunHistory(Collection<string> newValues)
    {
        lock (_historyLock)
        {
            try
            {
                var filePath = Path.Combine(Variables.ReboundDataFolder, "RunHistory", $"history.xml");

                if (!Directory.Exists(Variables.ReboundDataFolder))
                    Directory.CreateDirectory(Variables.ReboundDataFolder);

                if (!Directory.Exists(Path.Combine(Variables.ReboundDataFolder, "RunHistory")))
                    Directory.CreateDirectory(Path.Combine(Variables.ReboundDataFolder, "RunHistory"));

                var doc = new XmlDocument();

                if (File.Exists(filePath))
                    doc.Load(filePath);
                else
                {
                    var declaration = doc.CreateXmlDeclaration("1.0", "utf-8", null);
                    doc.AppendChild(declaration);

                    var root = doc.CreateElement("Settings");
                    doc.AppendChild(root);
                }

                var rootElement = doc.DocumentElement ?? doc.AppendChild(doc.CreateElement("Settings")) as XmlElement;

                // Remove existing history node if it exists
                var historyNode = rootElement?.SelectSingleNode("RunHistory");
                if (historyNode != null)
                    rootElement?.RemoveChild(historyNode);

                // Recreate history node
                var newHistoryElement = doc.CreateElement("RunHistory");
                foreach (var value in newValues ?? [])
                {
                    var entryElement = doc.CreateElement("Entry");
                    entryElement.InnerText = value;
                    newHistoryElement.AppendChild(entryElement);
                }

                rootElement?.AppendChild(newHistoryElement);

                doc.Save(filePath);
            }
            catch { }
        }
    }

    private void Page_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
            Cancel();
    }
}
